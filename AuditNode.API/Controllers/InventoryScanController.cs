using AuditNode.API.Errors;
using AuditNode.API.Filters;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AuditNode.API.Controllers;

[Authorize]
[ApiController]
[Route("api/v1/inventory")]
[ScanRequestBodyLimit]
public class InventoryScanController : ControllerBase
{
    /// <summary>Largest accepted scan body; 5000 normal rows fit inside it.</summary>
    public const long MaxScanBytes = 2 * 1024 * 1024;

    private readonly IProjectScanService _scanService;

    public InventoryScanController(IProjectScanService scanService)
    {
        _scanService = scanService;
    }

    [HttpPost("scan/preview")]
    [RequestSizeLimit(MaxScanBytes)]
    [EnableRateLimiting("inventory-import")]
    [ProducesResponseType(typeof(ProjectScanAnswerDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    public async Task<IActionResult> Preview(
        [FromBody] ProjectScanRequestDto request, CancellationToken cancellationToken)
    {
        var result = await _scanService.PreviewAsync(request, cancellationToken);
        return ToActionResult(result);
    }

    [HttpPost("scan")]
    [RequestSizeLimit(MaxScanBytes)]
    [EnableRateLimiting("inventory-import")]
    [ProducesResponseType(typeof(ProjectScanAnswerDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    public async Task<IActionResult> Apply(
        [FromBody] ProjectScanRequestDto request, CancellationToken cancellationToken)
    {
        var result = await _scanService.ApplyAsync(request, cancellationToken);
        return ToActionResult(result);
    }

    private IActionResult ToActionResult(ProjectScanResult result) =>
        result.Status switch
        {
            ProjectScanStatus.Success => Ok(result.Answer),
            ProjectScanStatus.Invalid => BadRequest(Problem(400, "The project scan is invalid.", result.Error)),
            ProjectScanStatus.Conflict => Conflict(ProblemWithScan(result.Answer!)),
            _ => StatusCode(500, Problem(500, "The project scan could not be completed.", null))
        };

    private ProblemDetails Problem(int status, string title, string? detail)
    {
        var problem = ApiProblem.Create(ControllerContext.HttpContext, status, title);
        if (!string.IsNullOrWhiteSpace(detail)) problem.Detail = detail;
        return problem;
    }

    private ProblemDetails ProblemWithScan(ProjectScanAnswerDto scan)
    {
        var problem = Problem(409, "The project scan contains conflicts.", null);
        problem.Extensions["scan"] = scan;
        return problem;
    }
}
