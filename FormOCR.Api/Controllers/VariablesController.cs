using FormOCR.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace FormOCR.Api.Controllers;

public record UpdateVariableRequest(string? StandardizedName, string? Description, string? DataType);
public record ReviewMappingRequest(string Action, string? StandardizedName);

[ApiController]
[Route("api/variables")]
public class VariablesController(FieldDiscoveryService discovery) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var (addedVars, addedMappings) = await discovery.SyncAsync(ct);
        return Ok(await discovery.GetDashboardAsync(addedVars, addedMappings, ct));
    }

    [HttpPost("discover")]
    public async Task<IActionResult> Discover(CancellationToken ct)
    {
        var (addedVars, addedMappings) = await discovery.SyncAsync(ct);
        return Ok(await discovery.GetDashboardAsync(addedVars, addedMappings, ct));
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, UpdateVariableRequest req, CancellationToken ct)
    {
        var updated = await discovery.UpdateVariableAsync(id, req.StandardizedName, req.Description, req.DataType, ct);
        if (updated is null) return NotFound();
        return Ok(await discovery.GetDashboardAsync(0, 0, ct));
    }

    [HttpPost("mappings/{mappingId:int}/review")]
    public async Task<IActionResult> ReviewMapping(int mappingId, ReviewMappingRequest req, CancellationToken ct)
    {
        try
        {
            var reviewed = await discovery.ReviewMappingAsync(mappingId, req.Action, req.StandardizedName, ct);
            if (reviewed is null) return NotFound();
            return Ok(await discovery.GetDashboardAsync(0, 0, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
