using System.Text.Json;
using FormOCR.Api.Data;
using FormOCR.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FormOCR.Api.Controllers;

public record ProcessResponse(string FileName, string SourceType, int Pages, List<FormField> Fields);
public record SaveRequest(string FileName, string SourceType, List<FormField> Fields);

[ApiController]
[Route("api")]
public class FormsController(IDocumentOcrEngine ocr, FormOcrDbContext db) : ControllerBase
{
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
        return Ok(new { id = record.Id });
    }

    [HttpGet("forms")]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await db.FormRecords.AsNoTracking()
            .OrderByDescending(r => r.ProcessedAt)
            .Select(r => new { r.Id, r.FileName, r.SourceType, r.ProcessedAt, r.FieldCount, r.AverageConfidence })
            .ToListAsync(ct));

    [HttpGet("forms/{id:int}")]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
    {
        var r = await db.FormRecords.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return NotFound();

        return Ok(new
        {
            r.Id, r.FileName, r.SourceType, r.ProcessedAt, r.FieldCount, r.AverageConfidence,
            Fields = JsonSerializer.Deserialize<List<FormField>>(r.FieldsJson)
        });
    }

    [HttpDelete("forms/{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) =>
        await db.FormRecords.Where(x => x.Id == id).ExecuteDeleteAsync(ct) == 0 ? NotFound() : NoContent();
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