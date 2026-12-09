using FormOCR.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace FormOCR.Api.Controllers;

[ApiController]
[Route("api/reports")]
public class ReportsController(ReportService reports) : ControllerBase
{
    [HttpPost("preview")]
    public async Task<IActionResult> Preview(ReportBuildRequest req, CancellationToken ct)
    {
        try
        {
            return Ok(await reports.PreviewAsync(req, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("generate")]
    public async Task<IActionResult> Generate(ReportBuildRequest req, CancellationToken ct)
    {
        try
        {
            return Ok(await reports.GenerateAsync(req, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("history")]
    public async Task<IActionResult> History(CancellationToken ct) =>
        Ok(await reports.GetHistoryAsync(ct));

    [HttpGet("history/{id:int}/download")]
    public async Task<IActionResult> Download(int id, CancellationToken ct)
    {
        var file = await reports.GetDownloadAsync(id, ct);
        if (file is null) return NotFound(new { error = "Report file not found." });
        return File(file.Value.Bytes, file.Value.ContentType, file.Value.DownloadName);
    }

    [HttpDelete("history/{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) =>
        await reports.DeleteAsync(id, ct) ? NoContent() : NotFound();
}
