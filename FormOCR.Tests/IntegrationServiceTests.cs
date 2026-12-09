using System.Text.Json;
using FormOCR.Api.Controllers;
using FormOCR.Api.Data;
using FormOCR.Api.Services;
using FormOCR.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FormOCR.Tests;

public class IntegrationServiceTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly FormOcrDbContext _db;

    public IntegrationServiceTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        var opts = new DbContextOptionsBuilder<FormOcrDbContext>()
            .UseSqlite(_conn)
            .Options;
        _db = new FormOcrDbContext(opts);
        _db.Database.EnsureCreated();
        _db.EnsureRegistryTables();
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
    }

    private sealed class StubTargetAdapter(bool configured, Func<IntegrationRecordPayload, TargetPushResult>? onPush = null)
        : IIntegrationTargetAdapter
    {
        public List<IntegrationRecordPayload> Received { get; } = [];

        public TargetStatusDto Describe() => configured
            ? new TargetStatusDto(true, "Test Manufacturing API", "https://target.local/ingest", true, "Connected")
            : new TargetStatusDto(false, "Not Configured", null, true, "No target configured");

        public Task<TargetPushResult> PushAsync(IntegrationRecordPayload payload, CancellationToken ct = default)
        {
            if (onPush is not null)
            {
                var res = onPush(payload);
                if (res.Success) Received.Add(payload);
                return Task.FromResult(res);
            }

            if (!configured)
                return Task.FromResult(new TargetPushResult(false, "TargetNotConfigured"));

            Received.Add(payload);
            return Task.FromResult(new TargetPushResult(true));
        }
    }

    [Fact]
    public async Task Preview_ValidatesTypesRequiredFieldsDuplicatesAndPreservesUnmapped()
    {
        var validFields1 = new List<FormField>
        {
            new() { Name = "Machine ID", Value = "CNC-04", Confidence = 0.99, Page = 1, Labeled = true },
            new() { Name = "Quantity", Value = "120", Confidence = 0.97, Page = 1, Labeled = true },
            new() { Name = "Inspection Date", Value = "07/12/2026", Confidence = 0.95, Page = 1, Labeled = true },
            new() { Name = "Special Note", Value = "Winter check", Confidence = 0.92, Page = 1, Labeled = true }
        };

        var invalidFields = new List<FormField>
        {
            // Missing required "Machine ID", invalid number "not-a-num" for Quantity
            new() { Name = "Quantity", Value = "not-a-num", Confidence = 0.95, Page = 1, Labeled = true },
            new() { Name = "Inspection Date", Value = "bad-date", Confidence = 0.90, Page = 1, Labeled = true }
        };

        _db.FormRecords.AddRange(
            new FormRecord { FileName = "valid_1.png", SourceType = "image", ProcessedAt = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), FieldCount = 4, FieldsJson = JsonSerializer.Serialize(validFields1) },
            new FormRecord { FileName = "valid_dup.png", SourceType = "image", ProcessedAt = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc), FieldCount = 4, FieldsJson = JsonSerializer.Serialize(validFields1) },
            new FormRecord { FileName = "invalid_types.png", SourceType = "image", ProcessedAt = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc), FieldCount = 2, FieldsJson = JsonSerializer.Serialize(invalidFields) },
            new FormRecord { FileName = "corrupt.png", SourceType = "image", ProcessedAt = new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc), FieldCount = 1, FieldsJson = "{broken" });
        await _db.SaveChangesAsync();

        var discovery = new FieldDiscoveryService(_db);
        await discovery.SyncAsync();

        var svc = new IntegrationService(_db, discovery, new StubTargetAdapter(configured: false));

        // Approve standardization & mark Machine ID required
        var machVar = await _db.DiscoveredVariables.SingleAsync(v => v.OriginalName == "Machine ID");
        var qtyVar = await _db.DiscoveredVariables.SingleAsync(v => v.OriginalName == "Quantity");
        var dateVar = await _db.DiscoveredVariables.SingleAsync(v => v.OriginalName == "Inspection Date");

        await svc.UpsertFieldRuleAsync(machVar.Id, "AssetCode", isRequired: true, approvedForIntegration: true, dataType: "identifier", standardizedName: "Machine Identifier");
        await svc.UpsertFieldRuleAsync(qtyVar.Id, "ProducedQty", isRequired: false, approvedForIntegration: true, dataType: "number", standardizedName: "Unit Quantity");
        await svc.UpsertFieldRuleAsync(dateVar.Id, null, isRequired: false, approvedForIntegration: true, dataType: "date", standardizedName: "Inspection Date");

        var preview = await svc.BuildPreviewAsync();

        Assert.False(preview.Target.IsConfigured);
        Assert.Equal(4, preview.Summary.TotalLegacyForms);
        Assert.Equal(1, preview.Summary.ReadyForIntegration);
        Assert.Equal(2, preview.Summary.ValidationErrorRecords);
        Assert.Equal(1, preview.Summary.DuplicateRecords);
        Assert.True(preview.Summary.UnmappedVariablesCount >= 1); // Special Note stays unmapped

        var readyRec = Assert.Single(preview.Records, r => r.FileName == "valid_1.png");
        Assert.Equal("ready", readyRec.Status);
        Assert.Equal(3, readyRec.MappedFields.Count);
        Assert.Contains(readyRec.MappedFields, m => m.OriginalName == "Machine ID" && m.TargetName == "AssetCode" && m.Value == "CNC-04");
        Assert.Contains(readyRec.UnmappedFields, u => u.OriginalName == "Special Note" && u.Value == "Winter check");

        var dupRec = Assert.Single(preview.Records, r => r.FileName == "valid_dup.png");
        Assert.Equal("duplicate", dupRec.Status);
        Assert.Equal(readyRec.FormId, dupRec.DuplicateOfFormId);

        var invalidRec = Assert.Single(preview.Records, r => r.FileName == "invalid_types.png");
        Assert.Equal("invalid", invalidRec.Status);
        Assert.Contains(invalidRec.Errors, e => e.Contains("Quantity"));
        Assert.Contains(invalidRec.Errors, e => e.Contains("Inspection Date"));
        Assert.Contains(invalidRec.Errors, e => e.Contains("Missing required"));

        var corruptRec = Assert.Single(preview.Records, r => r.FileName == "corrupt.png");
        Assert.Equal("invalid", corruptRec.Status);
        Assert.Contains(corruptRec.Errors, e => e.Contains("Malformed"));
    }

    [Fact]
    public async Task Execute_HandlesFailureAndRetryAndPreventsDuplicateReimport()
    {
        var formFields = new List<FormField>
        {
            new() { Name = "Equipment ID", Value = "PUMP-09", Confidence = 0.99, Page = 1, Labeled = true },
            new() { Name = "Ambient Temp", Value = "4", Confidence = 0.96, Page = 1, Labeled = true }
        };

        var f1 = new FormRecord
        {
            FileName = "maint_1.png",
            SourceType = "image",
            ProcessedAt = DateTime.UtcNow.AddMinutes(-2),
            FieldCount = 2,
            FieldsJson = JsonSerializer.Serialize(formFields)
        };
        var f2 = new FormRecord
        {
            FileName = "maint_2_dup.png",
            SourceType = "image",
            ProcessedAt = DateTime.UtcNow,
            FieldCount = 2,
            FieldsJson = JsonSerializer.Serialize(formFields)
        };
        _db.FormRecords.AddRange(f1, f2);
        await _db.SaveChangesAsync();

        var discovery = new FieldDiscoveryService(_db);
        await discovery.SyncAsync();
        foreach (var v in await _db.DiscoveredVariables.ToListAsync())
            await discovery.UpdateVariableAsync(v.Id, v.OriginalName, "Verified variable", v.DataType);

        // 1. Failing target attempt (simulates unconfigured or unreachable target)
        var failingAdapter = new StubTargetAdapter(configured: true, _ => new TargetPushResult(false, "Target 503 Unavailable"));
        var svcFail = new IntegrationService(_db, discovery, failingAdapter);
        var failSummary = await svcFail.ExecuteAsync([f1.Id, f2.Id]);

        Assert.Equal(2, failSummary.Requested);
        Assert.Equal(0, failSummary.Integrated);
        Assert.Equal(1, failSummary.Failed);
        Assert.Equal(1, failSummary.SkippedDuplicate);

        var hist1 = await svcFail.GetHistoryAsync();
        Assert.Equal(0, hist1.IntegratedCount);
        Assert.Equal(1, hist1.FailedCount);
        Assert.Equal(2, hist1.PendingCount);
        var failedLog = Assert.Single(hist1.Logs);
        Assert.Equal("failed", failedLog.Status);
        Assert.Contains("503", failedLog.ErrorMessage);

        // 2. Retry against healthy target adapter
        var healthyAdapter = new StubTargetAdapter(configured: true);
        var svcOk = new IntegrationService(_db, discovery, healthyAdapter);
        var retrySummary = await svcOk.RetryLogAsync(failedLog.Id);

        Assert.NotNull(retrySummary);
        Assert.Equal(1, retrySummary!.Integrated);
        Assert.Equal(0, retrySummary.Failed);
        Assert.Single(healthyAdapter.Received);
        Assert.Equal(f1.Id, healthyAdapter.Received[0].FormId);
        Assert.Equal("maint_1.png", healthyAdapter.Received[0].FileName);

        // 3. Re-executing same form ID must skip as already integrated
        var dupExec = await svcOk.ExecuteAsync([f1.Id]);
        Assert.Equal(0, dupExec.Integrated);
        Assert.Equal(1, dupExec.SkippedAlreadyIntegrated);
        Assert.Single(healthyAdapter.Received);

        // 4. Verify FormRecords remain completely intact
        Assert.Equal(2, await _db.FormRecords.CountAsync());
    }

    [Fact]
    public void ConfiguredHttpTargetAdapter_ReportsUnconfiguredWhenNoEndpointSet()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
        var adapter = new ConfiguredHttpTargetAdapter(config, new DummyFactory());

        var desc = adapter.Describe();
        Assert.False(desc.IsConfigured);
        Assert.True(desc.RequiresAdapter);
    }

    private sealed class DummyFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
