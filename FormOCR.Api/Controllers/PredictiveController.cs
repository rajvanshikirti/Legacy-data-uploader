using FormOCR.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace FormOCR.Api.Controllers;

[ApiController]
[Route("api/predictive")]
public class PredictiveController(PredictiveMaintenanceService predictive) : ControllerBase
{
    [HttpGet("dashboard")]
    public async Task<IActionResult> Dashboard(
        [FromQuery] string? scope,
        [FromQuery] int horizonDays = 30,
        [FromQuery] int forecastMonths = 3,
        CancellationToken ct = default) =>
        Ok(await predictive.EvaluateAsync(new PredictiveRunRequest(scope, horizonDays, forecastMonths, SavePredictions: false), ct));

    [HttpPost("run")]
    public async Task<IActionResult> Run(PredictiveRunRequest req, CancellationToken ct = default) =>
        Ok(await predictive.EvaluateAsync(req with { SavePredictions = true }, ct));

    [HttpGet("history")]
    public async Task<IActionResult> History(CancellationToken ct = default) =>
        Ok(await predictive.GetHistoryAsync(ct));

    [HttpPut("history/{id:int}/outcome")]
    public async Task<IActionResult> RecordOutcome(int id, RecordOutcomeRequest req, CancellationToken ct = default)
    {
        try
        {
            var updated = await predictive.RecordOutcomeAsync(id, req.ActualOutcome, req.Notes, ct);
            if (updated is null) return NotFound();
            return Ok(updated);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
