using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AuditNode.API.Controllers;

/// <summary>
/// The installation overview: general figures for the Overview page of the administration
/// console. Read-only by design - the route declares only <c>HttpGet</c>.
/// </summary>
[Authorize(Policy = "SystemAdminOnly")]
[ApiController]
[Route("api/v1/admin/overview")]
public sealed class AdminOverviewController(IAdminOverviewService overview) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(AdminOverviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AdminOverviewDto>> Get(CancellationToken cancellationToken = default)
    {
        return Ok(await overview.GetOverviewAsync(cancellationToken));
    }
}
