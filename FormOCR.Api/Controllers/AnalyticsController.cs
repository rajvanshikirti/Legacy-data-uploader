using FormOCR.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace FormOCR.Api.Controllers;

[ApiController]
[Route("api/analytics")]
public class AnalyticsController(AnalyticsService analytics) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(
        [FromQuery] string? scope,
        [FromQuery] string? machine,
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] string? failureType,
        [FromQuery] string? department,
        [FromQuery] string? shift,
        [FromQuery] string? customField,
        [FromQuery] string? customValue,
        CancellationToken ct = default)
    {
        var req = new AnalyticsFilterRequest(
            scope,
            machine,
            dateFrom,
            dateTo,
            failureType,
            department,
            shift,
            customField,
            customValue);

        return Ok(await analytics.AnalyzeAsync(req, ct));
    }
}
