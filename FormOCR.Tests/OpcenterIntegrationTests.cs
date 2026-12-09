using System.Net;
using System.Text;
using System.Text.Json;
using FormOCR.Api.Data;
using FormOCR.Api.Services;
using FormOCR.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace FormOCR.Tests;

public class OpcenterIntegrationTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly FormOcrDbContext _db;

    public OpcenterIntegrationTests()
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

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Auth)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
            return Task.FromResult(handler(request));
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class DummyEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "FormOCR.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private (OpcenterIntegrationService Service, StubHttpHandler Handler) CreateService(Func<HttpRequestMessage, HttpResponseMessage> onHttp)
    {
        var handler = new StubHttpHandler(onHttp);
        var dp = new EphemeralDataProtectionProvider();
        var discovery = new FieldDiscoveryService(_db);
        var opConnector = new OpcenterMesConnector(new StubFactory(handler));
        var sync = new DataSyncService(_db, discovery, dp, [opConnector]);
        var svc = new OpcenterIntegrationService(_db, sync, discovery, opConnector, dp);
        return (svc, handler);
    }

    [Fact]
    public async Task Workspace_WhenNoOpcenterConfigured_ClearlyLabelsNotConfigured()
    {
        var (svc, _) = CreateService(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var ws = await svc.GetWorkspaceAsync();

        Assert.Equal("Not Configured", ws.OverallStatus);
        Assert.True(ws.ReadOnlyEnforced);
        Assert.Empty(ws.Connections);
        Assert.NotEmpty(ws.RequiredSetupChecklist);

        var conn = await svc.CreateConnectionAsync(new OpcenterConnectionRequest(
            "Unconfigured-Opcenter", "production", "not-configured", "ProductionOrders",
            "ModifiedAt", "OrderId", "none", null, null, true, 0));

        var testRes = await svc.TestConnectionAsync(conn.Id);
        Assert.False(testRes!.Value.Result.Success);
        Assert.Equal("not_configured", testRes.Value.Result.Status);
    }

    [Fact]
    public async Task ReadOnlyODataFlow_TestsPreviewImportDedupeMappingErrorRetryAndAnalyticsCompatibility()
    {
        // Legacy OCR form containing "Machine ID" and historical production log
        _db.FormRecords.Add(new FormRecord
        {
            FileName = "legacy_log.png",
            SourceType = "image",
            ProcessedAt = new DateTime(2020, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            FieldCount = 2,
            FieldsJson = JsonSerializer.Serialize(new List<FormField>
            {
                new() { Name = "Machine ID", Value = "CNC-04", Labeled = true },
                new() { Name = "Date", Value = "01/05/2020", Labeled = true }
            })
        });
        await _db.SaveChangesAsync();

        bool failNext = false;
        var (svc, handler) = CreateService(req =>
        {
            if (failNext)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { ReasonPhrase = "Unauthorized" };

            var odataJson = """
            {
              "@odata.context": "https://opcenter.local/odata/$metadata#ProductionOrders",
              "value": [
                {
                  "OrderId": "OP-1001",
                  "Machine No": "CNC-04",
                  "Date": "10/02/2026",
                  "Breakdown Reason": "Spindle Fault",
                  "Downtime": "40 mins",
                  "ModifiedAt": "2026-12-08T10:00:00Z"
                },
                {
                  "OrderId": "OP-1002",
                  "Machine No": "MILL-07",
                  "Date": "11/02/2026",
                  "Status": "OK",
                  "Downtime": "0 mins",
                  "ModifiedAt": "2026-12-08T11:00:00Z"
                }
              ]
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(odataJson, Encoding.UTF8, "application/json")
            };
        });

        var conn = await svc.CreateConnectionAsync(new OpcenterConnectionRequest(
            "Opcenter-PlantA", "orders", "https://opcenter.local/sit-svc/odata", "ProductionOrders",
            "ModifiedAt", "OrderId", "bearer", null, "secret-opcenter-token", true, 30));

        // Secret must be masked
        Assert.True(conn.HasSecret);
        Assert.Equal("••••••••", conn.MaskedSecret);

        // 1. Test connection (must issue HTTP GET with Bearer token)
        var testRes = await svc.TestConnectionAsync(conn.Id);
        Assert.True(testRes!.Value.Result.Success);
        Assert.Equal("connected", testRes.Value.Result.Status);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Equal("Bearer secret-opcenter-token", handler.Requests[0].Auth);

        // 2. Preview BEFORE importing: must NOT write to FormRecords, must detect suggested legacy mapping Machine No <-> Machine ID
        var preview = await svc.PreviewImportAsync(conn.Id);
        Assert.NotNull(preview);
        Assert.True(preview!.Success);
        Assert.Equal(2, preview.RetrievedCount);
        Assert.Equal(2, preview.NewCount);
        Assert.Equal(1, await _db.FormRecords.CountAsync()); // still only legacy form!
        Assert.Contains(preview.Records[0].Fields, f => f.OriginalName == "Machine No" && f.SuggestedLegacyMatch == "Machine ID");

        // 3. Confirmed import (commit all 2 records)
        var job1 = await svc.CommitImportAsync(conn.Id, null);
        Assert.Equal("completed", job1!.Status);
        Assert.Equal(2, job1.RecordsInserted);
        Assert.Equal("2026-12-08T11:00:00Z", job1.WatermarkAfter);
        Assert.Equal(3, await _db.FormRecords.CountAsync());

        // Legacy form untouched; synced records preserve Opcenter source prefix & ID
        var synced = await _db.FormRecords.AsNoTracking().Where(r => r.SourceType == "sync:opcenter_mes").ToListAsync();
        Assert.Equal(2, synced.Count);
        Assert.Contains(synced, s => s.FileName == "Opcenter-PlantA::OP-1001");

        // 4. Re-preview / re-import with incremental watermark -> 0 new records (no duplicates)
        var preview2 = await svc.PreviewImportAsync(conn.Id);
        Assert.Equal(0, preview2!.NewCount);
        Assert.Equal(0, preview2.UpdatedCount);
        Assert.Contains("$filter=", handler.Requests.Last().Url);

        // 5. Simulate HTTP 401 failure -> error logged cleanly without exposing token, then retry succeeds
        failNext = true;
        var failJob = await svc.CommitImportAsync(conn.Id, null);
        Assert.Equal("failed", failJob!.Status);
        Assert.DoesNotContain("secret-opcenter-token", failJob.ErrorMessage ?? "");

        failNext = false;
        var retryJob = await svc.RetryJobAsync(failJob.Id);
        Assert.Equal("completed", retryJob!.Status);

        // 6. Verify compatibility with AnalyticsService (all 3 records: 1 legacy + 2 Opcenter)
        var analytics = new AnalyticsService(_db, new FieldDiscoveryService(_db));
        var ana = await analytics.AnalyzeAsync(new AnalyticsFilterRequest(Scope: "verified"));
        Assert.Equal(3, ana.Summary.TotalRecordsAnalysed);
        Assert.Equal(1, ana.Summary.TotalBreakdowns); // OP-1001 Spindle Fault
        Assert.Equal(40, ana.Summary.TotalDowntimeMinutes);
    }
}
