using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using FormOCR.Api.Data;
using FormOCR.Api.Services;
using FormOCR.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace FormOCR.Tests;

public class ReportServiceTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly FormOcrDbContext _db;
    private readonly string _tempRoot;

    public ReportServiceTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        var opts = new DbContextOptionsBuilder<FormOcrDbContext>()
            .UseSqlite(_conn)
            .Options;
        _db = new FormOcrDbContext(opts);
        _db.Database.EnsureCreated();
        _db.EnsureRegistryTables();

        _tempRoot = Path.Combine(Path.GetTempPath(), "FormOCR_ReportTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    private sealed class FakeHostEnv(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "FormOCR.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private async Task SeedSampleDataAsync()
    {
        _db.FormRecords.AddRange(
            new FormRecord
            {
                FileName = "winter_cnc_01.png", SourceType = "image",
                ProcessedAt = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), FieldCount = 5,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine No", Value = "CNC-04", Confidence = 0.98, Page = 1, Labeled = true },
                    new() { Name = "Date", Value = "14/01/2021", Confidence = 0.99, Page = 1, Labeled = true },
                    new() { Name = "Breakdown Reason", Value = "Seal Leak, High Temp", Confidence = 0.95, Page = 1, Labeled = true },
                    new() { Name = "Downtime", Value = "45 mins", Confidence = 0.97, Page = 1, Labeled = true },
                    new() { Name = "Shift", Value = "Night", Confidence = 0.96, Page = 1, Labeled = true }
                })
            },
            new FormRecord
            {
                FileName = "curr_cnc_02.png", SourceType = "image",
                ProcessedAt = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc), FieldCount = 5,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine ID", Value = "CNC-04", Confidence = 0.99, Page = 1, Labeled = true },
                    new() { Name = "Date", Value = "12/02/2026", Confidence = 0.99, Page = 1, Labeled = true },
                    new() { Name = "Breakdown Reason", Value = "Seal Leak, High Temp", Confidence = 0.96, Page = 1, Labeled = true },
                    new() { Name = "Downtime", Value = "2 hrs", Confidence = 0.94, Page = 1, Labeled = true },
                    new() { Name = "Shift", Value = "Day", Confidence = 0.95, Page = 1, Labeled = true }
                })
            },
            new FormRecord
            {
                FileName = "summer_mill.png", SourceType = "image",
                ProcessedAt = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc), FieldCount = 4,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine ID", Value = "MILL-07", Confidence = 0.97, Page = 1, Labeled = true },
                    new() { Name = "Date", Value = "18/07/2026", Confidence = 0.99, Page = 1, Labeled = true },
                    new() { Name = "Breakdown Reason", Value = "Coolant Pump", Confidence = 0.92, Page = 1, Labeled = true },
                    new() { Name = "Downtime", Value = "30 mins", Confidence = 0.95, Page = 1, Labeled = true }
                })
            });
        await _db.SaveChangesAsync();

        var discovery = new FieldDiscoveryService(_db);
        await discovery.SyncAsync();
        var machNo = await _db.DiscoveredVariables.SingleAsync(v => v.OriginalName == "Machine No");
        await discovery.UpdateVariableAsync(machNo.Id, "Machine ID", "Standard machine ID", "identifier");
    }

    [Fact]
    public async Task Generate_PdfExcelAndCsv_PreserveTraceabilityAndMatchAnalytics()
    {
        await SeedSampleDataAsync();

        var discovery = new FieldDiscoveryService(_db);
        var analytics = new AnalyticsService(_db, discovery);
        var reports = new ReportService(_db, analytics, new FakeHostEnv(_tempRoot));

        var expectedAnalytics = await analytics.AnalyzeAsync(new AnalyticsFilterRequest());

        // 1. PDF generation
        var pdfRes = await reports.GenerateAsync(new ReportBuildRequest(ReportName: "Winter Executive Report", ReportType: "comprehensive", Format: "pdf"));
        Assert.Equal("completed", pdfRes.Report.Status);
        Assert.Equal(3, pdfRes.Report.RecordCount);
        var pdfDownload = await reports.GetDownloadAsync(pdfRes.Report.Id);
        Assert.NotNull(pdfDownload);
        Assert.Equal("application/pdf", pdfDownload!.Value.ContentType);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdfDownload.Value.Bytes, 0, 5));

        // 2. Excel generation & structure check
        var xlsxRes = await reports.GenerateAsync(new ReportBuildRequest(ReportName: "Excel Export", ReportType: "comprehensive", Format: "xlsx"));
        var xlsxDownload = await reports.GetDownloadAsync(xlsxRes.Report.Id);
        Assert.NotNull(xlsxDownload);
        using (var ms = new MemoryStream(xlsxDownload!.Value.Bytes))
        using (var wb = new XLWorkbook(ms))
        {
            Assert.True(wb.Worksheets.Contains("Summary & Limitations"));
            Assert.True(wb.Worksheets.Contains("Filtered Records"));
            Assert.True(wb.Worksheets.Contains("Original vs Standardized"));
            Assert.True(wb.Worksheets.Contains("Standardized Variables"));
            Assert.True(wb.Worksheets.Contains("Machine Breakdown"));
            Assert.True(wb.Worksheets.Contains("Failure Reasons"));
            Assert.True(wb.Worksheets.Contains("Trends & Seasonal"));

            // Verify accuracy matches AnalyticsService
            var wsSum = wb.Worksheet("Summary & Limitations");
            Assert.Equal(expectedAnalytics.Summary.TotalRecordsAnalysed, wsSum.Cell(5, 2).GetValue<int>());
            Assert.Equal(expectedAnalytics.Summary.TotalBreakdowns, wsSum.Cell(7, 2).GetValue<int>());
            Assert.Equal(expectedAnalytics.Summary.TotalDowntimeMinutes, wsSum.Cell(8, 2).GetValue<double>());

            // Verify original and standardized field names preserved separately
            var wsTrace = wb.Worksheet("Original vs Standardized");
            var rows = wsTrace.RowsUsed().Skip(1).Select(r => (Orig: r.Cell(3).GetString(), Std: r.Cell(4).GetString())).ToList();
            Assert.Contains(rows, x => x.Orig == "Machine No" && x.Std == "Machine ID");
        }

        // 3. CSV escaping & multiple targets
        var csvRes = await reports.GenerateAsync(new ReportBuildRequest(ReportType: "all_records", Format: "csv", CsvTarget: "records"));
        var csvDownload = await reports.GetDownloadAsync(csvRes.Report.Id);
        var csvText = Encoding.UTF8.GetString(csvDownload!.Value.Bytes);
        Assert.Contains("\"Seal Leak, High Temp\"", csvText); // quoted comma preserved
        Assert.Contains("Machine No [Machine ID]", csvText);

        var csvSeasonal = await reports.GenerateAsync(new ReportBuildRequest(ReportType: "seasonal_analysis", Format: "csv", CsvTarget: "seasonal"));
        var seasonalText = Encoding.UTF8.GetString((await reports.GetDownloadAsync(csvSeasonal.Report.Id))!.Value.Bytes);
        Assert.Contains("Winter (Dec-Feb)", seasonalText);
        Assert.Contains("Summer (Jun-Aug)", seasonalText);

        // 4. Report History lists all 4 reports
        var history = await reports.GetHistoryAsync();
        Assert.Equal(4, history.Count);
        Assert.All(history, h => Assert.True(h.FileAvailable));
    }

    [Fact]
    public async Task PreviewAndFilters_HandleEmptyDatasetAndValidation()
    {
        await SeedSampleDataAsync();

        var discovery = new FieldDiscoveryService(_db);
        var analytics = new AnalyticsService(_db, discovery);
        var reports = new ReportService(_db, analytics, new FakeHostEnv(_tempRoot));

        // Invalid date range rejected
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reports.PreviewAsync(new ReportBuildRequest(DateFrom: new DateTime(2026, 12, 10), DateTo: new DateTime(2026, 12, 1))));

        // Invalid format rejected
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reports.GenerateAsync(new ReportBuildRequest(Format: "docx")));

        // Custom filter (Machine = MILL-07)
        var filteredPreview = await reports.PreviewAsync(new ReportBuildRequest(Machine: "MILL-07"));
        Assert.Equal(1, filteredPreview.Summary.TotalRecordsAnalysed);
        Assert.Equal("MILL-07", filteredPreview.AppliedFilters["Machine"]);

        // Empty result set (no matching machine) handled cleanly
        var emptyPdf = await reports.GenerateAsync(new ReportBuildRequest(Machine: "NON-EXISTENT-99", Format: "pdf"));
        Assert.Equal(0, emptyPdf.Report.RecordCount);
        Assert.Equal("completed", emptyPdf.Report.Status);
    }

    [Fact]
    public async Task LargeRecordExport_Exports250VariedFormsCleanly()
    {
        for (int i = 1; i <= 250; i++)
        {
            _db.FormRecords.Add(new FormRecord
            {
                FileName = $"bulk_form_{i:000}.png",
                SourceType = "image",
                ProcessedAt = DateTime.UtcNow.AddMinutes(-i),
                FieldCount = 4,
                FieldsJson = JsonSerializer.Serialize(new List<FormField>
                {
                    new() { Name = "Machine ID", Value = $"M-{(i % 5) + 1:00}", Labeled = true },
                    new() { Name = "Date", Value = $"{(i % 28) + 1:02d}/{(i % 12) + 1:02d}/2026", Labeled = true },
                    new() { Name = "Breakdown Reason", Value = i % 2 == 0 ? "Sensor Drift" : "Belt Wear", Labeled = true },
                    new() { Name = "Downtime", Value = $"{10 + i} mins", Labeled = true },
                    new() { Name = $"CustomMetric_{i % 3}", Value = (i * 1.5).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture), Labeled = true }
                })
            });
        }
        await _db.SaveChangesAsync();

        var discovery = new FieldDiscoveryService(_db);
        var analytics = new AnalyticsService(_db, discovery);
        var reports = new ReportService(_db, analytics, new FakeHostEnv(_tempRoot));

        var xlsx = await reports.GenerateAsync(new ReportBuildRequest(ReportName: "Bulk 250", Format: "xlsx"));
        Assert.Equal(250, xlsx.Report.RecordCount);
        Assert.True(xlsx.Report.FileSizeBytes > 5000);

        var csv = await reports.GenerateAsync(new ReportBuildRequest(ReportName: "Bulk 250 CSV", Format: "csv", CsvTarget: "records"));
        Assert.Equal(250, csv.Report.RecordCount);
        var csvText = Encoding.UTF8.GetString((await reports.GetDownloadAsync(csv.Report.Id))!.Value.Bytes);
        Assert.Contains("CustomMetric_0", csvText);
        Assert.Contains("CustomMetric_1", csvText);
        Assert.Contains("CustomMetric_2", csvText);
    }
}
