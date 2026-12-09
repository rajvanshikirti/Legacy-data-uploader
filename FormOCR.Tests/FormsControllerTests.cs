using System.Text;
using FormOCR.Api.Controllers;
using FormOCR.Api.Data;
using FormOCR.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Tests;

public class FormsControllerTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly FormOcrDbContext _db;

    public FormsControllerTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        var opts = new DbContextOptionsBuilder<FormOcrDbContext>()
            .UseSqlite(_conn)
            .Options;
        _db = new FormOcrDbContext(opts);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
    }

    private sealed class StubOcrEngine(Func<Stream, string, OcrDocumentResult>? onRecognize = null, bool healthy = true)
        : IDocumentOcrEngine
    {
        public Task<bool> IsHealthyAsync(CancellationToken ct = default) => Task.FromResult(healthy);

        public Task<OcrDocumentResult> RecognizeAsync(Stream content, string fileName, CancellationToken ct = default) =>
            Task.FromResult(onRecognize?.Invoke(content, fileName) ?? new OcrDocumentResult());
    }

    private static IFormFile MakeFile(string name, byte[] bytes) =>
        new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name);

    [Fact]
    public async Task Health_ReturnsEngineStatus()
    {
        var ctrl = new FormsController(new StubOcrEngine(healthy: true), _db);
        var ok = Assert.IsType<OkObjectResult>(await ctrl.Health(CancellationToken.None));
        Assert.Contains("True", ok.Value!.ToString());
    }

    [Fact]
    public async Task Process_RejectsEmptyOrUnsupportedFiles()
    {
        var ctrl = new FormsController(new StubOcrEngine(), _db);

        Assert.IsType<BadRequestObjectResult>(await ctrl.Process(MakeFile("empty.jpg", []), CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await ctrl.Process(MakeFile("notes.txt", "hi"u8.ToArray()), CancellationToken.None));
    }

    [Fact]
    public async Task Process_CsvFile_ParsesWithoutCallingOcr()
    {
        var ctrl = new FormsController(new StubOcrEngine((_, _) => throw new InvalidOperationException("Should not run OCR")), _db);
        var file = MakeFile("form.csv", Encoding.UTF8.GetBytes("Operator,Jamie\nShift,Night"));

        var ok = Assert.IsType<OkObjectResult>(await ctrl.Process(file, CancellationToken.None));
        var res = Assert.IsType<ProcessResponse>(ok.Value);
        Assert.Equal("csv", res.SourceType);
        Assert.Equal(2, res.Fields.Count);
        Assert.Equal("Jamie", res.Fields[0].Value);
    }

    [Fact]
    public async Task Process_CameraJpegUpload_ReturnsParsedFields()
    {
        string? seenFileName = null;
        var engine = new StubOcrEngine((_, name) =>
        {
            seenFileName = name;
            return new OcrDocumentResult
            {
                Pages = 1,
                Regions =
                [
                    new OcrRegion { Text = "Operator: Jamie", Confidence = 0.97, Page = 1, Box = [10, 10, 200, 35] },
                    new OcrRegion { Text = "Machine: MILL-04", Confidence = 0.89, Page = 1, Box = [10, 50, 210, 75] }
                ]
            };
        });

        var ctrl = new FormsController(engine, _db);
        var file = MakeFile("capture_2026-12-07.jpg", [0xFF, 0xD8, 0xFF, 0xE0]);

        var ok = Assert.IsType<OkObjectResult>(await ctrl.Process(file, CancellationToken.None));
        var res = Assert.IsType<ProcessResponse>(ok.Value);
        Assert.Equal("capture_2026-12-07.jpg", seenFileName);
        Assert.Equal("image", res.SourceType);
        Assert.Equal(2, res.Fields.Count);
        Assert.Equal("Operator", res.Fields[0].Name);
        Assert.Equal("Jamie", res.Fields[0].Value);
    }

    [Fact]
    public async Task Process_WhenOcrOffline_Returns502()
    {
        var engine = new StubOcrEngine((_, _) => throw new HttpRequestException("offline"));
        var ctrl = new FormsController(engine, _db);

        var res = Assert.IsType<ObjectResult>(await ctrl.Process(MakeFile("snap.jpg", [1, 2, 3]), CancellationToken.None));
        Assert.Equal(502, res.StatusCode);
    }

    [Fact]
    public async Task SaveListGetDelete_RoundTripPersistsFormFields()
    {
        var ctrl = new FormsController(new StubOcrEngine(), _db);
        var fields = new List<FormField>
        {
            new() { Name = "Operator", Value = "Jamie", Confidence = 0.97, Page = 1, Labeled = true },
            new() { Name = "Temp", Value = "72C", Confidence = 0.83, Page = 1, Labeled = true }
        };

        var saveOk = Assert.IsType<OkObjectResult>(await ctrl.Save(new SaveRequest("capture.jpg", "image", fields), CancellationToken.None));
        Assert.NotNull(saveOk.Value);

        var listOk = Assert.IsType<OkObjectResult>(await ctrl.List(CancellationToken.None));
        var records = Assert.IsAssignableFrom<IEnumerable<object>>(listOk.Value);
        Assert.Single(records);

        var saved = await _db.FormRecords.AsNoTracking().SingleAsync();
        Assert.Equal("capture.jpg", saved.FileName);
        Assert.Equal(2, saved.FieldCount);
        Assert.Equal(0.90, saved.AverageConfidence!.Value, 3);

        var getOk = Assert.IsType<OkObjectResult>(await ctrl.Get(saved.Id, CancellationToken.None));
        Assert.NotNull(getOk.Value);

        Assert.IsType<NoContentResult>(await ctrl.Delete(saved.Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await ctrl.Get(saved.Id, CancellationToken.None));
    }

    [Fact]
    public async Task AllRecords_ReturnsEmptyWhenDatabaseHasNoForms()
    {
        var ctrl = new FormsController(new StubOcrEngine(), _db);

        var ok = Assert.IsType<OkObjectResult>(await ctrl.AllRecords(CancellationToken.None));
        var res = Assert.IsType<AllRecordsResponse>(ok.Value);

        Assert.Equal(0, res.TotalForms);
        Assert.Equal(0, res.TotalRecords);
        Assert.Equal(0, res.MalformedForms);
        Assert.Empty(res.Records);
    }

    [Fact]
    public async Task AllRecords_ConsolidatesVariedFormsAndHandlesMalformedJsonSafely()
    {
        _db.FormRecords.AddRange(
            new FormRecord
            {
                FileName = "log_a.png",
                SourceType = "image",
                ProcessedAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
                FieldCount = 2,
                AverageConfidence = 0.95,
                FieldsJson = "[{\"Name\":\"Operator\",\"Value\":\"Jamie\",\"Confidence\":0.98,\"Page\":1,\"Labeled\":true},{\"Name\":\"Text 1\",\"Value\":\"SHIFT A\",\"Confidence\":0.92,\"Page\":2,\"Labeled\":false}]"
            },
            new FormRecord
            {
                FileName = "maint_b.csv",
                SourceType = "csv",
                ProcessedAt = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc),
                FieldCount = 3,
                AverageConfidence = null,
                FieldsJson = "[{\"name\":\"Equipment ID\",\"value\":\"PUMP-09\",\"confidence\":null,\"page\":1,\"labeled\":true},{\"name\":\"Ambient Temp\",\"value\":\"4 C\",\"confidence\":null,\"page\":1,\"labeled\":true},{\"name\":\"Fault Code\",\"value\":\"E-402\",\"confidence\":null,\"page\":1,\"labeled\":true}]"
            },
            new FormRecord
            {
                FileName = "corrupt.png",
                SourceType = "image",
                ProcessedAt = new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc),
                FieldCount = 1,
                FieldsJson = "{not-valid-json"
            },
            new FormRecord
            {
                FileName = "empty_fields.png",
                SourceType = "image",
                ProcessedAt = new DateTime(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc),
                FieldCount = 0,
                FieldsJson = ""
            });
        await _db.SaveChangesAsync();

        var ctrl = new FormsController(new StubOcrEngine(), _db);
        var ok = Assert.IsType<OkObjectResult>(await ctrl.AllRecords(CancellationToken.None));
        var res = Assert.IsType<AllRecordsResponse>(ok.Value);

        Assert.Equal(4, res.TotalForms);
        Assert.Equal(5, res.TotalRecords);
        Assert.Equal(1, res.MalformedForms);
        Assert.Equal(5, res.Records.Count);

        // Ordered newest first: maint_b.csv (3 fields), then log_a.png (2 fields)
        Assert.Equal("maint_b.csv", res.Records[0].FileName);
        Assert.Equal("Equipment ID", res.Records[0].Name);
        Assert.Equal("PUMP-09", res.Records[0].Value);
        Assert.Null(res.Records[0].Confidence);

        var pageTwo = Assert.Single(res.Records, r => r.Page == 2);
        Assert.Equal("log_a.png", pageTwo.FileName);
        Assert.Equal("Text 1", pageTwo.Name);
        Assert.False(pageTwo.Labeled);
        Assert.Equal(0.92, pageTwo.Confidence!.Value, 3);

        // Verify Get() also handles malformed JSON safely without throwing
        var corruptId = await _db.FormRecords.Where(r => r.FileName == "corrupt.png").Select(r => r.Id).SingleAsync();
        Assert.IsType<OkObjectResult>(await ctrl.Get(corruptId, CancellationToken.None));
    }
}
