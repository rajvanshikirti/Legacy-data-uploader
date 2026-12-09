using ClosedXML.Excel;
using FormOCR.Api.Data;
using FormOCR.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Tests;

public class DataSyncTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly FormOcrDbContext _db;
    private readonly string _tempDir;

    public DataSyncTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        var opts = new DbContextOptionsBuilder<FormOcrDbContext>()
            .UseSqlite(_conn)
            .Options;
        _db = new FormOcrDbContext(opts);
        _db.Database.EnsureCreated();
        _db.EnsureRegistryTables();

        _tempDir = Path.Combine(Path.GetTempPath(), "FormOCR_SyncTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private DataSyncService CreateSyncService()
    {
        var dp = new EphemeralDataProtectionProvider();
        var connectors = new IDataSourceConnector[]
        {
            new CsvExcelConnector(),
            new SqliteExternalConnector(),
            new RestApiConnector(new DummyHttpFactory()),
            new UnsupportedEnterpriseConnector("opc_ua", "OPC UA", "OPC UA", "OPC UA SDK missing")
        };
        return new DataSyncService(_db, new FieldDiscoveryService(_db), dp, connectors);
    }

    private sealed class DummyHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Fact]
    public async Task CsvAndExcel_ConfigureTestIncrementalUpdateDuplicateAndSecretProtection()
    {
        // Seed a historical OCR record that must NEVER be overwritten by sync
        _db.FormRecords.Add(new FormRecord
        {
            FileName = "legacy_scan.png",
            SourceType = "image",
            ProcessedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            FieldCount = 1,
            FieldsJson = "[{\"Name\":\"Operator\",\"Value\":\"LegacyUser\",\"Labeled\":true}]"
        });
        await _db.SaveChangesAsync();

        var csvPath = Path.Combine(_tempDir, "plant_events.csv");
        await File.WriteAllTextAsync(csvPath,
            "RecordId,UpdatedAt,Machine,Breakdown Reason,Downtime,VibrationPeak\n" +
            "EVT-1,2026-12-01T08:00:00Z,CNC-04,Seal Leak,45 mins,4.2\n" +
            "EVT-2,2026-12-02T09:00:00Z,MILL-07,Belt Wear,20 mins,2.1\n");

        var svc = CreateSyncService();

        // 1. Register source with secret -> verify secret is masked and never exposed
        var src = await svc.CreateSourceAsync(new UpsertDataSourceRequest(
            Name: "Plant-CSV",
            SourceType: "csv_excel",
            DataCategory: "downtime",
            ConnectionTarget: csvPath,
            QueryOrEndpoint: null,
            WatermarkField: "UpdatedAt",
            SourceIdField: "RecordId",
            AuthType: "api_key",
            AuthHeaderName: "X-API-Key",
            AuthSecret: "super-secret-token-123",
            IsEnabled: true,
            SyncIntervalMinutes: 15));

        Assert.True(src.HasSecret);
        Assert.Equal("••••••••", src.MaskedSecret);

        // 2. Test connectivity
        var testRes = await svc.TestConnectionAsync(src.Id);
        Assert.NotNull(testRes);
        Assert.True(testRes!.Value.Result.Success);
        Assert.Equal("connected", testRes.Value.Result.Status);

        // 3. Initial sync -> 2 inserted
        var job1 = await svc.RunSyncAsync(src.Id, "manual");
        Assert.NotNull(job1);
        Assert.Equal("completed", job1!.Status);
        Assert.Equal(2, job1.RecordsRetrieved);
        Assert.Equal(2, job1.RecordsInserted);
        Assert.Equal(0, job1.RecordsUpdated);
        Assert.Equal("2026-12-02T09:00:00Z", job1.WatermarkAfter);

        // Dynamic Field Discovery automatically registered new incoming variable "VibrationPeak"
        Assert.True(await _db.DiscoveredVariables.AnyAsync(v => v.OriginalName == "VibrationPeak"));

        // 4. Re-sync unchanged -> incremental watermark retrieves 0
        var job2 = await svc.RunSyncAsync(src.Id, "scheduled");
        Assert.Equal(0, job2!.RecordsRetrieved);
        Assert.Equal(0, job2.RecordsInserted);

        // 5. Update EVT-2 with newer watermark + add EVT-3 + add duplicate payload under EVT-4
        await File.WriteAllTextAsync(csvPath,
            "RecordId,UpdatedAt,Machine,Breakdown Reason,Downtime,VibrationPeak\n" +
            "EVT-1,2026-12-01T08:00:00Z,CNC-04,Seal Leak,45 mins,4.2\n" +
            "EVT-2,2026-12-03T10:00:00Z,MILL-07,Belt Replaced,35 mins,1.4\n" +
            "EVT-3,2026-12-04T11:00:00Z,PRESS-02,Hydraulic Drop,60 mins,5.8\n");

        var job3 = await svc.RunSyncAsync(src.Id, "manual");
        Assert.Equal(2, job3!.RecordsRetrieved); // EVT-2 and EVT-3 > 2026-12-02
        Assert.Equal(1, job3.RecordsInserted);  // EVT-3
        Assert.Equal(1, job3.RecordsUpdated);   // EVT-2 updated in place
        Assert.Equal("2026-12-04T11:00:00Z", job3.WatermarkAfter);

        // Historical OCR record untouched
        var legacy = await _db.FormRecords.AsNoTracking().SingleAsync(r => r.FileName == "legacy_scan.png");
        Assert.Contains("LegacyUser", legacy.FieldsJson);

        // Verify Excel (.xlsx) ingestion also works
        var xlsxPath = Path.Combine(_tempDir, "orders.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Orders");
            ws.Cell(1, 1).Value = "OrderId"; ws.Cell(1, 2).Value = "Machine"; ws.Cell(1, 3).Value = "OutputQty";
            ws.Cell(2, 1).Value = "ORD-100"; ws.Cell(2, 2).Value = "CNC-04"; ws.Cell(2, 3).Value = 220;
            wb.SaveAs(xlsxPath);
        }

        var xlsxSrc = await svc.CreateSourceAsync(new UpsertDataSourceRequest(
            "Plant-Excel", "csv_excel", "orders", xlsxPath, "Orders", null, "OrderId", "none", null, null, true, 0));
        var jobXlsx = await svc.RunSyncAsync(xlsxSrc.Id);
        Assert.Equal("completed", jobXlsx!.Status);
        Assert.Equal(1, jobXlsx.RecordsInserted);

        // Unchanged Excel file is skipped incrementally by file timestamp
        var jobXlsxUnchanged = await svc.RunSyncAsync(xlsxSrc.Id);
        Assert.Equal(0, jobXlsxUnchanged!.RecordsRetrieved);

        // Touch/rewrite file with identical record content -> duplicate hash skipped
        File.SetLastWriteTimeUtc(xlsxPath, DateTime.UtcNow.AddSeconds(5));
        var jobXlsxDup = await svc.RunSyncAsync(xlsxSrc.Id);
        Assert.Equal(1, jobXlsxDup!.RecordsRetrieved);
        Assert.Equal(1, jobXlsxDup.DuplicatesSkipped);
        Assert.Equal(0, jobXlsxDup.RecordsInserted);
    }

    [Fact]
    public async Task ExternalSqlite_FailedConnectionAndRetryWorkSafely()
    {
        var extDbPath = Path.Combine(_tempDir, "external_mes.db");
        var missingSrcPath = Path.Combine(_tempDir, "missing_mes.db");

        var svc = CreateSyncService();
        var src = await svc.CreateSourceAsync(new UpsertDataSourceRequest(
            "External-SQLite", "sqlite", "machine_status", missingSrcPath, "MachineEvents", "EventTime", "EventId", "none", null, null, true, 0));

        // 1. Failing sync logs cleanly
        var failJob = await svc.RunSyncAsync(src.Id, "manual");
        Assert.Equal("failed", failJob!.Status);
        Assert.Contains("not found", failJob.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 2. Create actual external SQLite database and point source to it
        await using (var extConn = new SqliteConnection($"Data Source={extDbPath}"))
        {
            await extConn.OpenAsync();
            await using var cmd = extConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE MachineEvents (EventId TEXT, EventTime TEXT, Machine TEXT, Status TEXT);
                INSERT INTO MachineEvents VALUES ('EV-10', '2026-12-05T08:00:00Z', 'WELD-03', 'Running');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        await svc.UpdateSourceAsync(src.Id, new UpsertDataSourceRequest(
            "External-SQLite", "sqlite", "machine_status", extDbPath, "MachineEvents", "EventTime", "EventId", "none", null, null, true, 0));

        // 3. Retry failed job -> succeeds
        var retryJob = await svc.RetryJobAsync(failJob.Id);
        Assert.NotNull(retryJob);
        Assert.Equal("retry", retryJob!.TriggerType);
        Assert.Equal("completed", retryJob.Status);
        Assert.Equal(1, retryJob.RecordsInserted);

        // 4. Unsupported enterprise connector reports missing dependency honestly
        var opc = await svc.CreateSourceAsync(new UpsertDataSourceRequest(
            "ShopFloor-PLC", "opc_ua", "machine_status", "opc.tcp://plc.local:4840", null, null, null, "none", null, null, true, 0));
        var opcTest = await svc.TestConnectionAsync(opc.Id);
        Assert.False(opcTest!.Value.Result.Success);
        Assert.Equal("unconfigured_dependency", opcTest.Value.Result.Status);

        var history = await svc.ListHistoryAsync();
        Assert.Equal(2, history.Count);
    }
}
