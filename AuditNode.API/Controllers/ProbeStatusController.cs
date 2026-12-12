using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AuditNode.API.Controllers;

/// <summary>
/// Current probe status, the transitions kept for one port, and the settings an owner or editor
/// may change. Visibility is the catalog rule: ownership or a label grant.
/// </summary>
[Authorize]
[ApiController]
[Route("api/v1/probe-status")]
public sealed class ProbeStatusController(IProbeStatusService probeStatus) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<ProbeStatusDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ProbeStatusDto>>> GetStatuses(
        CancellationToken cancellationToken = default) =>
        Ok(await probeStatus.GetVisibleAsync(cancellationToken));

    [HttpGet("{portMappingId:guid}/history")]
    [ProducesResponseType(typeof(IReadOnlyList<ProbeStatusChangeDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ProbeStatusChangeDto>>> GetHistory(
        Guid portMappingId,
        CancellationToken cancellationToken = default)
    {
        var history = await probeStatus.GetHistoryAsync(portMappingId, cancellationToken);
        return history is null
            ? NotFound(Problem(404, "Port mapping was not found."))
            : Ok(history);
    }

    [HttpPut("{portMappingId:guid}/settings")]
    [ProducesResponseType(typeof(ProbeStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProbeStatusDto>> UpdateSettings(
        Guid portMappingId,
        [FromBody] UpdateProbeSettingsDto dto,
        CancellationToken cancellationToken = default)
    {
        var result = await probeStatus.UpdateSettingsAsync(portMappingId, dto, cancellationToken);
        return result.Status switch
        {
            ProbeSettingsStatus.Success when result.Mapping is not null => Ok(result.Mapping),
            ProbeSettingsStatus.InvalidRequest => BadRequest(Problem(400, "Probe settings are not valid.")),
            ProbeSettingsStatus.NotFound => NotFound(Problem(404, "Port mapping was not found.")),
            ProbeSettingsStatus.Forbidden => Forbid(),
            _ => StatusCode(500, Problem(500, "The probe settings could not be stored."))
        };
    }

    private static ProblemDetails Problem(int status, string title) => new()
    {
        Status = status,
        Title = title
    };
}
