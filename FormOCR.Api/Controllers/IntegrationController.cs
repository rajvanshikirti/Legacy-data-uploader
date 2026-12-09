using FormOCR.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace FormOCR.Api.Controllers;

public record UpdateFieldRuleRequest(
    string? TargetFieldName,
    bool IsRequired,
    bool ApprovedForIntegration,
    string? DataType,
    string? StandardizedName);

public record ExecuteIntegrationRequest(List<int> FormIds);

[ApiController]
[Route("api/integration")]
public class IntegrationController(IntegrationService integration) : ControllerBase
{
    [HttpGet("preview")]
    public async Task<IActionResult> Preview(CancellationToken ct) =>
        Ok(await integration.BuildPreviewAsync(ct));

    [HttpPut("rules/{variableId:int}")]
    public async Task<IActionResult> UpdateRule(int variableId, UpdateFieldRuleRequest req, CancellationToken ct)
    {
        var updated = await integration.UpsertFieldRuleAsync(
            variableId,
            req.TargetFieldName,
            req.IsRequired,
            req.ApprovedForIntegration,
            req.DataType,
            req.StandardizedName,
            ct);
        if (updated is null) return NotFound();
        return Ok(await integration.BuildPreviewAsync(ct));
    }

    [HttpPost("execute")]
    public async Task<IActionResult> Execute(ExecuteIntegrationRequest req, CancellationToken ct)
    {
        if (req.FormIds is not { Count: > 0 })
            return BadRequest(new { error = "Select at least one validated record to integrate." });

        return Ok(await integration.ExecuteAsync(req.FormIds, ct));
    }

    [HttpGet("history")]
    public async Task<IActionResult> History(CancellationToken ct) =>
        Ok(await integration.GetHistoryAsync(ct));

    [HttpPost("history/{logId:int}/retry")]
    public async Task<IActionResult> Retry(int logId, CancellationToken ct)
    {
        var summary = await integration.RetryLogAsync(logId, ct);
        if (summary is null) return NotFound();
        return Ok(summary);
    }
}
