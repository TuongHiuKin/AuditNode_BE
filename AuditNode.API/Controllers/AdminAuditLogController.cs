using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AuditNode.API.Controllers;

/// <summary>
/// The administrative audit log: who changed what on the administration pages, newest first.
/// Read-only by design - the route declares only <c>HttpGet</c>, because an entry is a record of
/// a change that already happened, not a resource a client may edit.
/// </summary>
[Authorize(Policy = "SystemAdminOnly")]
[ApiController]
[Route("api/v1/admin/audit-log")]
public sealed class AdminAuditLogController(IAdminAuditLogService auditLog) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<AdminAuditLogEntryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<AdminAuditLogEntryDto>>> List(
        [FromQuery] string? action,
        [FromQuery] string? user,
        [FromQuery] int first = 0,
        [FromQuery] int max = 50,
        CancellationToken cancellationToken = default)
    {
        if (first < 0 || max is < 1 or > 100) return BadRequest();
        if (!string.IsNullOrWhiteSpace(action) && !AdminAuditActions.IsKnown(action)) return BadRequest();

        return Ok(await auditLog.ListAsync(first, max, action, user, cancellationToken));
    }
}
