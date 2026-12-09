using FormOCR.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace FormOCR.Api.Controllers;

public record ToggleSourceRequest(bool IsEnabled);

[ApiController]
[Route("api/sync")]
public class SyncController(DataSyncService sync) : ControllerBase
{
    [HttpGet("capabilities")]
    public IActionResult Capabilities() => Ok(sync.ListCapabilities());

    [HttpGet("sources")]
    public async Task<IActionResult> Sources(CancellationToken ct) =>
        Ok(await sync.ListSourcesAsync(ct));

    [HttpPost("sources")]
    public async Task<IActionResult> CreateSource(UpsertDataSourceRequest req, CancellationToken ct)
    {
        try
        {
            return Ok(await sync.CreateSourceAsync(req, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPut("sources/{id:int}")]
    public async Task<IActionResult> UpdateSource(int id, UpsertDataSourceRequest req, CancellationToken ct)
    {
        try
        {
            var updated = await sync.UpdateSourceAsync(id, req, ct);
            return updated is null ? NotFound() : Ok(updated);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPatch("sources/{id:int}/enabled")]
    public async Task<IActionResult> ToggleEnabled(int id, ToggleSourceRequest req, CancellationToken ct)
    {
        var updated = await sync.ToggleEnabledAsync(id, req.IsEnabled, ct);
        return updated is null ? NotFound() : Ok(updated);
    }

    [HttpDelete("sources/{id:int}")]
    public async Task<IActionResult> DeleteSource(int id, CancellationToken ct) =>
        await sync.DeleteSourceAsync(id, ct) ? NoContent() : NotFound();

    [HttpPost("sources/{id:int}/test")]
    public async Task<IActionResult> TestConnection(int id, CancellationToken ct)
    {
        var res = await sync.TestConnectionAsync(id, ct);
        return res is null ? NotFound() : Ok(new { source = res.Value.Source, result = res.Value.Result });
    }

    [HttpPost("sources/{id:int}/run")]
    public async Task<IActionResult> RunSync(int id, CancellationToken ct)
    {
        var job = await sync.RunSyncAsync(id, "manual", ct);
        return job is null ? NotFound() : Ok(job);
    }

    [HttpGet("history")]
    public async Task<IActionResult> History(CancellationToken ct) =>
        Ok(await sync.ListHistoryAsync(ct));

    [HttpPost("history/{jobId:int}/retry")]
    public async Task<IActionResult> Retry(int jobId, CancellationToken ct)
    {
        var job = await sync.RetryJobAsync(jobId, ct);
        return job is null ? NotFound() : Ok(job);
    }
}
