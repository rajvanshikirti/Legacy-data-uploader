using System.Text.Json;
using FormOCR.Api.Data;
using FormOCR.Api.Services;
using FormOCR.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Api.Controllers;

public record ProcessResponse(string FileName, string SourceType, int Pages, List<FormField> Fields);
public record SaveRequest(string FileName, string SourceType, List<FormField> Fields);
public record ExtractedFieldRecord(
    int FormId,
    string FileName,
    string SourceType,
    DateTime ProcessedAt,
    string Name,
    string Value,
    double? Confidence,
    int Page,
    bool Labeled);
public record AllRecordsResponse(
    int TotalForms,
    int TotalRecords,
    int MalformedForms,
    List<ExtractedFieldRecord> Records);

[ApiController]
[Route("api")]
public class FormsController(IDocumentOcrEngine ocr, FormOcrDbContext db, FieldDiscoveryService? discovery = null) : ControllerBase
{
    private static readonly JsonSerializerOptions FieldJsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly string[] ImageTypes = [".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".webp"];

    [HttpGet("health")]
    public async Task<IActionResult> Health(CancellationToken ct) =>
        Ok(new { ocr = await ocr.IsHealthyAsync(ct) });

    [HttpPost("forms/process")]
    [RequestSizeLimit(50_000_000)]
    public async Task<IActionResult> Process(IFormFile file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            return BadRequest(new { error = "No file uploaded." });

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();

        try
        {
            if (ext == ".csv")
            {
                using var reader = new StreamReader(file.OpenReadStream());
                var rows = CsvFieldParser.Parse(await reader.ReadToEndAsync(ct));
                return Ok(new ProcessResponse(file.FileName, "csv", 1, rows));
            }

            if (ext != ".pdf" && !ImageTypes.Contains(ext))
                return BadRequest(new { error = $"Unsupported file type '{ext}'." });

            await using var stream = file.OpenReadStream();
            var doc = await ocr.RecognizeAsync(stream, file.FileName, ct);
            var type = ext == ".pdf" ? "pdf" : "image";
            return Ok(new ProcessResponse(file.FileName, type, doc.Pages, FormLineParser.Parse(doc.Regions)));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return StatusCode(504, new { error = "The OCR service took too long to respond." });
        }
        catch (HttpRequestException)
        {
            return StatusCode(502, new { error = "The OCR service is unreachable. Make sure it is running." });
        }
    }

    [HttpPost("forms")]
    public async Task<IActionResult> Save(SaveRequest req, CancellationToken ct)
    {
        if (req.Fields is not { Count: > 0 })
            return BadRequest(new { error = "No fields to save." });

        var scores = req.Fields.Where(f => f.Confidence.HasValue).Select(f => f.Confidence!.Value).ToList();
        var record = new FormRecord
        {
            FileName = req.FileName,
            SourceType = req.SourceType,
            ProcessedAt = DateTime.UtcNow,
            FieldCount = req.Fields.Count,
            AverageConfidence = scores.Count > 0 ? scores.Average() : null,
            FieldsJson = JsonSerializer.Serialize(req.Fields)
        };

        db.FormRecords.Add(record);
        await db.SaveChangesAsync(ct);
        if (discovery is not null)
            await discovery.SyncAsync(ct);
        return Ok(new { id = record.Id });
    }

    [HttpGet("forms")]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await db.FormRecords.AsNoTracking()
            .OrderByDescending(r => r.ProcessedAt)
            .Select(r => new { r.Id, r.FileName, r.SourceType, r.ProcessedAt, r.FieldCount, r.AverageConfidence })
            .ToListAsync(ct));

    [HttpGet("forms/records")]
    public async Task<IActionResult> AllRecords(CancellationToken ct)
    {
        var forms = await db.FormRecords.AsNoTracking()
            .OrderByDescending(r => r.ProcessedAt)
            .ThenByDescending(r => r.Id)
            .ToListAsync(ct);

        var records = new List<ExtractedFieldRecord>();
        int malformedForms = 0;

        foreach (var form in forms)
        {
            if (!TryDeserializeFields(form.FieldsJson, out var fields))
            {
                malformedForms++;
                continue;
            }

            foreach (var f in fields)
            {
                if (f is null) continue;
                records.Add(new ExtractedFieldRecord(
                    form.Id,
                    form.FileName,
                    form.SourceType,
                    form.ProcessedAt,
                    f.Name,
                    f.Value,
                    f.Confidence,
                    f.Page > 0 ? f.Page : 1,
                    f.Labeled));
            }
        }

        return Ok(new AllRecordsResponse(forms.Count, records.Count, malformedForms, records));
    }

    [HttpGet("forms/{id:int}")]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
    {
        var r = await db.FormRecords.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return NotFound();

        TryDeserializeFields(r.FieldsJson, out var fields);
        return Ok(new
        {
            r.Id, r.FileName, r.SourceType, r.ProcessedAt, r.FieldCount, r.AverageConfidence,
            Fields = fields
        });
    }

    private static bool TryDeserializeFields(string? json, out List<FormField> fields)
    {
        fields = [];
        if (string.IsNullOrWhiteSpace(json))
            return true;

        try
        {
            var parsed = JsonSerializer.Deserialize<List<FormField>>(json, FieldJsonOptions);
            if (parsed is null)
                return false;

            fields = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [HttpDelete("forms/{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        if (await db.FormRecords.Where(x => x.Id == id).ExecuteDeleteAsync(ct) == 0)
            return NotFound();
        if (discovery is not null)
            await discovery.SyncAsync(ct);
        return NoContent();
    }
}

/*
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace FormOCR.Api.Controllers
{
    [Route("[controller]")]
    public class FormsController : Controller
    {
        private readonly ILogger<FormsController> _logger;

        public FormsController(ILogger<FormsController> logger)
        {
            _logger = logger;
        }

        public IActionResult Index()
        {
            return View();
        }

        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View("Error!");
        }
    }
}
*/