using System.Text.Json;
using FormOCR.Api.Data;
using FormOCR.Api.Services;
using FormOCR.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Tests;

public class AnalyticsServiceTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly FormOcrDbContext _db;

    public AnalyticsServiceTests()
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

    private sealed class AlwaysOkTargetAdapter : IIntegrationTargetAdapter
    {
        public TargetStatusDto Describe() =>
            new(true, "Test Target", "https://target.local/api", true, "OK");

        public Task<TargetPushResult> PushAsync(IntegrationRecordPayload payload, CancellationToken ct = default) =>
            Task.FromResult(new TargetPushResult(true));
    }

    [Fact]
    public async Task Analyze_IntegratedRecords_ComputesExactMetricsUnitsDuplicatesAndComparisons()
    {
        // Form 1 (Historical 2021): CNC-04 breakdown, 45 mins, Seal Leak
        // Form 2 (Current 2026): CNC-04 breakdown using "Machine No" & "Fault Code", 1.5 hr (=90 min), Seal Leak
        // Form 3 (Current 2026): CNC-04 routine OK check, 0 mins (NOT a breakdown!)
        // Form 4 (Historical 2020): PRESS-02 breakdown, missing downtime "-", invalid date "unknown-date"
        // Form 5 (Current 2026): exact duplicate content of Form 2 (must be excluded from double counting)
        var forms = new[]
        {
            new FormRecord
            {
                FileName = "hist_cnc.png", SourceType = "image",
                ProcessedAt = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), FieldCount = 5,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine ID", Value = "CNC-04", Labeled = true },
                    new() { Name = "Date", Value = "14/01/2021", Labeled = true },
                    new() { Name = "Breakdown Reason", Value = "Seal Leak", Labeled = true },
                    new() { Name = "Downtime", Value = "45 mins", Labeled = true },
                    new() { Name = "Shift", Value = "Night", Labeled = true }
                })
            },
            new FormRecord
            {
                FileName = "curr_cnc.png", SourceType = "image",
                ProcessedAt = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc), FieldCount = 5,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine No", Value = "CNC-04", Labeled = true },
                    new() { Name = "Inspection Date", Value = "10/02/2026", Labeled = true },
                    new() { Name = "Fault Code", Value = "Seal Leak", Labeled = true },
                    new() { Name = "Downtime", Value = "1.5 hr", Labeled = true },
                    new() { Name = "Shift", Value = "Day", Labeled = true }
                })
            },
            new FormRecord
            {
                FileName = "curr_ok.png", SourceType = "image",
                ProcessedAt = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc), FieldCount = 4,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine ID", Value = "CNC-04", Labeled = true },
                    new() { Name = "Date", Value = "11/02/2026", Labeled = true },
                    new() { Name = "Status", Value = "OK", Labeled = true },
                    new() { Name = "Downtime", Value = "0 mins", Labeled = true }
                })
            },
            new FormRecord
            {
                FileName = "bad_date_press.png", SourceType = "image",
                ProcessedAt = new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc), FieldCount = 4,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Equipment ID", Value = "PRESS-02", Labeled = true },
                    new() { Name = "Date", Value = "unknown-date", Labeled = true },
                    new() { Name = "Breakdown Reason", Value = "Motor Overload", Labeled = true },
                    new() { Name = "Downtime", Value = "-", Labeled = true }
                })
            },
            new FormRecord
            {
                FileName = "curr_cnc_dup.png", SourceType = "image",
                ProcessedAt = new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc), FieldCount = 5,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine No", Value = "CNC-04", Labeled = true },
                    new() { Name = "Inspection Date", Value = "10/02/2026", Labeled = true },
                    new() { Name = "Fault Code", Value = "Seal Leak", Labeled = true },
                    new() { Name = "Downtime", Value = "1.5 hr", Labeled = true },
                    new() { Name = "Shift", Value = "Day", Labeled = true }
                })
            }
        };

        _db.FormRecords.AddRange(forms);
        await _db.SaveChangesAsync();

        var discovery = new FieldDiscoveryService(_db);
        await discovery.SyncAsync();

        // Standardize Machine No -> Machine ID & Fault Code -> Breakdown Reason
        var machNo = await _db.DiscoveredVariables.SingleAsync(v => v.OriginalName == "Machine No");
        await discovery.UpdateVariableAsync(machNo.Id, "Machine ID", "Standard machine identifier", "identifier");
        var faultCode = await _db.DiscoveredVariables.SingleAsync(v => v.OriginalName == "Fault Code");
        await discovery.UpdateVariableAsync(faultCode.Id, "Breakdown Reason", "Standard failure", "string");

        // Force-insert integrated logs for all 5 (including duplicate #5 to prove Analytics deduplication!)
        var integrationSvc = new IntegrationService(_db, discovery, new AlwaysOkTargetAdapter());
        await integrationSvc.ExecuteAsync([forms[0].Id, forms[1].Id, forms[2].Id, forms[3].Id]);
        _db.IntegrationLogs.Add(new IntegrationLog
        {
            FormId = forms[4].Id,
            FileName = forms[4].FileName,
            SourceType = "image",
            PayloadHash = IntegrationService.ComputePayloadHash("image", JsonSerializer.Deserialize<List<FormField>>(forms[4].FieldsJson)!),
            Status = "integrated",
            TargetSystem = "Test Target",
            MappedFieldCount = 2,
            UnmappedFieldCount = 3,
            PayloadSnapshotJson = JsonSerializer.Serialize(new IntegrationRecordPayload(
                forms[4].Id, forms[4].FileName, "image", forms[4].ProcessedAt, "", [],
                JsonSerializer.Deserialize<List<FormField>>(forms[4].FieldsJson)!
                    .Select(f => new IntegrationUnmappedFieldPayload(f.Name, f.Value, f.Confidence, 1, true, "")).ToList())),
            AttemptedAt = DateTime.UtcNow,
            IntegratedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();

        var analytics = new AnalyticsService(_db, discovery);
        var res = await analytics.AnalyzeAsync(new AnalyticsFilterRequest(Scope: "integrated"));

        Assert.Equal("integrated", res.ActiveScope);
        Assert.Equal(5, res.Accuracy.RawSourceRows);
        Assert.Equal(1, res.Accuracy.DuplicatesExcluded);
        Assert.Equal(4, res.Summary.TotalRecordsAnalysed);

        // Breakdowns: Form 1 (CNC-04), Form 2 (CNC-04), Form 4 (PRESS-02) = 3 (Form 3 is OK check!)
        Assert.Equal(3, res.Summary.TotalBreakdowns);
        // Valid downtime: 45 + 90 + 0 = 135 mins across 3 valid records (Form 4 "-" is missing, NOT 0!)
        Assert.Equal(135, res.Summary.TotalDowntimeMinutes);
        Assert.Equal(3, res.Accuracy.RecordsWithValidDowntime);
        Assert.Equal(1, res.Accuracy.RecordsWithMissingDowntime);

        // Machine-wise verification
        var cnc = Assert.Single(res.MachineBreakdown, m => m.Machine == "CNC-04");
        Assert.Equal(3, cnc.TotalRecords);
        Assert.Equal(2, cnc.BreakdownCount);
        Assert.Equal(135, cnc.TotalDowntimeMinutes);
        Assert.Equal(67.5, cnc.AverageDowntimeMinutes);

        var press = Assert.Single(res.MachineBreakdown, m => m.Machine == "PRESS-02");
        Assert.Equal(1, press.BreakdownCount);
        Assert.Equal(0, press.ValidDowntimeCount);
        Assert.Equal(1, press.MissingDowntimeCount);
        Assert.Null(press.AverageDowntimeMinutes);

        // Failure distribution
        var seal = Assert.Single(res.FailureDistribution, f => f.FailureType == "Seal Leak");
        Assert.Equal(2, seal.Count);
        Assert.True(seal.IsRepeated);
        Assert.Equal(135, seal.TotalDowntimeMinutes);

        // Time-based trends: Form 4 had "unknown-date", so 3 valid dates, 1 excluded
        Assert.Equal(3, res.Accuracy.RecordsWithValidDate);
        Assert.Equal(1, res.Accuracy.RecordsExcludedInvalidOrMissingDate);
        Assert.Equal(2, res.YearlyTrends.Count); // 2021 and 2026
        Assert.Contains(res.MonthlyTrends, t => t.Period == "2021-01" && t.BreakdownCount == 1 && t.TotalDowntimeMinutes == 45);
        Assert.Contains(res.MonthlyTrends, t => t.Period == "2026-02" && t.BreakdownCount == 1 && t.TotalRecords == 2 && t.TotalDowntimeMinutes == 90);

        // Historical vs Current comparison
        Assert.True(res.HistoricalVsCurrent.IsCompatible);
        Assert.Equal(1, res.HistoricalVsCurrent.Historical.BreakdownCount);
        Assert.Equal(1, res.HistoricalVsCurrent.Current.BreakdownCount);
        Assert.Equal(0.0, res.HistoricalVsCurrent.BreakdownDeltaPercent);
        Assert.Equal(100.0, res.HistoricalVsCurrent.DowntimeDeltaPercent); // 45 -> 90 = +100%
        Assert.Contains("CNC-04", res.HistoricalVsCurrent.RecurringMachines);

        // Filtering by Shift = Night
        var nightOnly = await analytics.AnalyzeAsync(new AnalyticsFilterRequest(Scope: "integrated", Shift: "Night"));
        Assert.Equal(1, nightOnly.Summary.TotalRecordsAnalysed);
        Assert.Equal(45, nightOnly.Summary.TotalDowntimeMinutes);
    }

    [Fact]
    public async Task Analyze_ProductionLogsWithoutBreakdowns_ReportsInsufficientDataWithoutFaking()
    {
        _db.FormRecords.AddRange(
            new FormRecord
            {
                FileName = "prod1.png", SourceType = "image",
                ProcessedAt = DateTime.UtcNow.AddDays(-1), FieldCount = 4,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine", Value = "LATHE-02", Labeled = true },
                    new() { Name = "Date", Value = "03-12-2010", Labeled = true },
                    new() { Name = "Quantity", Value = "34", Labeled = true },
                    new() { Name = "Scrap", Value = "0", Labeled = true }
                })
            },
            new FormRecord
            {
                FileName = "prod2.png", SourceType = "image",
                ProcessedAt = DateTime.UtcNow, FieldCount = 4,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine", Value = "LATHE-02", Labeled = true },
                    new() { Name = "Date", Value = "19/02/2026", Labeled = true },
                    new() { Name = "Quantity", Value = "399", Labeled = true },
                    new() { Name = "Scrap", Value = "14", Labeled = true }
                })
            });
        await _db.SaveChangesAsync();

        var analytics = new AnalyticsService(_db, new FieldDiscoveryService(_db));
        var res = await analytics.AnalyzeAsync(new AnalyticsFilterRequest());

        Assert.Equal("verified", res.ActiveScope);
        Assert.Equal(2, res.Summary.TotalRecordsAnalysed);
        Assert.False(res.Summary.HasBreakdownData);
        Assert.Equal(0, res.Summary.TotalBreakdowns);
        Assert.False(res.Summary.HasDowntimeData);
        Assert.False(res.HistoricalVsCurrent.IsCompatible);
        Assert.NotEmpty(res.Notices);
        Assert.Contains(res.NumericVariableSummaries, n => n.VariableName == "Quantity" && n.Sum == 433 && n.Average == 216.5);
    }
}
