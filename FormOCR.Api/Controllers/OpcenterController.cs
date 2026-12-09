using FormOCR.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace FormOCR.Api.Controllers;

public record OpcenterImportRequest(List<string>? SelectedExternalIds);

[ApiController]
[Route("api/opcenter")]
public class OpcenterController(OpcenterIntegrationService opcenter) : ControllerBase
{
    [HttpGet("workspace")]
    public async Task<IActionResult> Workspace(CancellationToken ct) =>
        Ok(await opcenter.GetWorkspaceAsync(ct));

    [HttpPost("connections")]
    public async Task<IActionResult> Create(OpcenterConnectionRequest req, CancellationToken ct)
    {
        try
        {
            return Ok(await opcenter.CreateConnectionAsync(req, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPut("connections/{id:int}")]
    public async Task<IActionResult> Update(int id, OpcenterConnectionRequest req, CancellationToken ct)
    {
        try
        {
            var updated = await opcenter.UpdateConnectionAsync(id, req, ct);
            return updated is null ? NotFound() : Ok(updated);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("connections/{id:int}/test")]
    public async Task<IActionResult> Test(int id, CancellationToken ct)
    {
        var res = await opcenter.TestConnectionAsync(id, ct);
        return res is null ? NotFound() : Ok(new { source = res.Value.Source, result = res.Value.Result });
    }

    [HttpPost("connections/{id:int}/preview")]
    public async Task<IActionResult> Preview(int id, CancellationToken ct)
    {
        var res = await opcenter.PreviewImportAsync(id, ct);
        return res is null ? NotFound() : Ok(res);
    }

    [HttpPost("connections/{id:int}/import")]
    public async Task<IActionResult> Import(int id, OpcenterImportRequest? req, CancellationToken ct)
    {
        var job = await opcenter.CommitImportAsync(id, req?.SelectedExternalIds, ct);
        return job is null ? NotFound() : Ok(job);
    }

    [HttpPost("history/{jobId:int}/retry")]
    public async Task<IActionResult> Retry(int jobId, CancellationToken ct)
    {
        var job = await opcenter.RetryJobAsync(jobId, ct);
        return job is null ? NotFound() : Ok(job);
    }
}
