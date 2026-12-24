using AuditNode.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AuditNode.Application.DTOs;

namespace AuditNode.API.Controllers;

[Authorize(Policy = "SystemAdminOnly")]
[ApiController]
[Route("api/v1/admin/users")]
public sealed class AdminUsersController(IIdentityAdminService identities, ILogger<AdminUsersController> logger) : ControllerBase
{
    private const string SelfActionError = "An administrator cannot lock, demote or delete the own account.";
    private const string LockedLastAdminError = "The last SystemAdmin cannot be disabled.";
    private const string DemotedLastAdminError = "The last SystemAdmin cannot be revoked.";
    private const string DeletedLastAdminError = "The last SystemAdmin cannot be deleted.";
    private const string OwnsCatalogError = "This user still owns catalog data. Delete or transfer it first, or lock the account instead.";
    private const string IdentityExistsError = "The username or email already exists.";
    private const string ProtectedIdentityError = "The emergency SystemAdmin cannot be modified through AuditNode.";

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<IdentityAdminUserDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<IdentityAdminUserDto>>> List([FromQuery] string? search, [FromQuery] int first = 0, [FromQuery] int max = 50, CancellationToken cancellationToken = default)
    {
        if (first < 0 || max is < 1 or > 100) return BadRequest();
        return Ok(await identities.ListUsersAsync(search, first, max, cancellationToken));
    }

    [HttpPut("{id}/status")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Status(string id, [FromBody] UpdateIdentityStatus request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id)) return BadRequest();
        using var auditScope = BeginMutationScope(id, request.Enabled ? "enable_identity" : "disable_identity");
        try
        {
            await identities.SetEnabledAsync(id, request.Enabled, cancellationToken);
            logger.LogInformation("Identity administration mutation completed. Enabled={Enabled}", request.Enabled);
            return NoContent();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { logger.LogWarning("Identity administration request canceled; destructive mutations complete safety verification before cancellation propagates."); throw; }
        catch (IdentityAuthenticationException) { return NotFound(new { error = "No user with that id exists." }); }
        catch (IdentityConflictException exception) { return ConflictFor(exception, LockedLastAdminError); }
        catch (IdentityProtectedException exception) { return ProtectedConflict(exception); }
        catch (IdentityMutationLockUnavailableException exception) { return MutationUnavailable(exception, "Identity administration is busy. Retry later."); }
        catch (IdentityInvariantViolationException exception) { return InvariantFailure(exception); }
        catch (IdentityConfigurationException exception) { return ConfigurationFailure(exception); }
        catch (IdentityUpstreamUnavailableException exception) { return UpstreamUnavailable(exception); }
    }

    [HttpPost]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Create([FromBody] CreateIdentityAdminUserDto request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password)) return BadRequest();
        try
        {
            var createdId = await identities.CreateUserAsync(request, cancellationToken);
            using var auditScope = BeginMutationScope(createdId, "create_identity");
            logger.LogInformation("System administrator created identity. SystemAdmin={SystemAdmin}", request.SystemAdmin);
            return StatusCode(StatusCodes.Status201Created);
        }
        catch (IdentityConflictException exception) { return ConflictFor(exception); }
        catch (IdentityValidationException exception) { return ValidationProblem(new ValidationProblemDetails(exception.Errors.ToDictionary(pair => pair.Key, pair => pair.Value))); }
        catch (IdentityMutationLockUnavailableException exception) { return MutationUnavailable(exception, "Identity administration is busy. Retry later."); }
        catch (IdentityInvariantViolationException exception) { return InvariantFailure(exception); }
        catch (IdentityConfigurationException exception) { return ConfigurationFailure(exception); }
        catch (IdentityUpstreamUnavailableException exception) { return UpstreamUnavailable(exception); }
    }

    [HttpPut("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Update(string id, [FromBody] UpdateIdentityAdminUserDto request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id)) return BadRequest();

        var missing = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(request.Username)) missing["username"] = ["A username is required."];
        if (string.IsNullOrWhiteSpace(request.Email)) missing["email"] = ["An email address is required."];
        if (missing.Count > 0) return ValidationProblem(new ValidationProblemDetails(missing));

        using var auditScope = BeginMutationScope(id, "update_identity");
        try
        {
            await identities.UpdateUserAsync(id, request, cancellationToken);
            logger.LogInformation("Identity administration edit completed.");
            return NoContent();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { logger.LogWarning("Identity administration request canceled."); throw; }
        catch (IdentityAuthenticationException) { return NotFound(new { error = "No user with that id exists." }); }
        catch (IdentityConflictException exception) { return ConflictFor(exception); }
        catch (IdentityValidationException exception) { return ValidationProblem(new ValidationProblemDetails(exception.Errors.ToDictionary(pair => pair.Key, pair => pair.Value))); }
        catch (IdentityMutationLockUnavailableException exception) { return MutationUnavailable(exception, "Identity administration is busy. Retry later."); }
        catch (IdentityInvariantViolationException exception) { return InvariantFailure(exception); }
        catch (IdentityConfigurationException exception) { return ConfigurationFailure(exception); }
        catch (IdentityUpstreamUnavailableException exception) { return UpstreamUnavailable(exception); }
    }

    [HttpPut("{id}/roles")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Roles(string id, [FromBody] UpdateSystemAdminRole request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id)) return BadRequest();
        using var auditScope = BeginMutationScope(id, request.SystemAdmin ? "grant_system_admin" : "revoke_system_admin");
        try
        {
            await identities.SetSystemAdminAsync(id, request.SystemAdmin, cancellationToken);
            logger.LogInformation("Identity administration mutation completed. SystemAdmin={SystemAdmin}", request.SystemAdmin);
            return NoContent();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { logger.LogWarning("Identity administration request canceled; destructive mutations complete safety verification before cancellation propagates."); throw; }
        catch (IdentityAuthenticationException) { return NotFound(new { error = "No user with that id exists." }); }
        catch (IdentityConflictException exception) { return ConflictFor(exception, DemotedLastAdminError); }
        catch (IdentityProtectedException exception) { return ProtectedConflict(exception); }
        catch (IdentityMutationLockUnavailableException exception) { return MutationUnavailable(exception, "Identity administration is busy. Retry later."); }
        catch (IdentityInvariantViolationException exception) { return InvariantFailure(exception); }
        catch (IdentityConfigurationException exception) { return ConfigurationFailure(exception); }
        catch (IdentityUpstreamUnavailableException exception) { return UpstreamUnavailable(exception); }
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id)) return BadRequest();
        using var auditScope = BeginMutationScope(id, "delete_identity");
        try
        {
            await identities.DeleteUserAsync(id, cancellationToken);
            logger.LogInformation("Identity administration deletion completed.");
            return NoContent();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { logger.LogWarning("Identity administration request canceled; destructive mutations complete safety verification before cancellation propagates."); throw; }
        catch (IdentityAuthenticationException) { return NotFound(); }
        catch (IdentityConflictException exception) { return ConflictFor(exception, DeletedLastAdminError); }
        catch (IdentityProtectedException exception) { return ProtectedConflict(exception); }
        catch (IdentityMutationLockUnavailableException exception) { return MutationUnavailable(exception, "Identity administration is busy. Retry later."); }
        catch (IdentityInvariantViolationException exception) { return InvariantFailure(exception); }
        catch (IdentityConfigurationException exception) { return ConfigurationFailure(exception); }
        catch (IdentityUpstreamUnavailableException exception) { return UpstreamUnavailable(exception); }
    }

    /// <summary>
    /// Every 409 carries a stable <c>code</c> beside the sentence: the code says why the change was
    /// refused, so a client does not have to read the wording to tell the cases apart.
    /// </summary>
    private IActionResult ConflictFor(IdentityConflictException exception, string? lastAdminError = null)
    {
        logger.LogWarning(exception, "Identity administration mutation rejected by invariant.");
        return exception.Reason switch
        {
            IdentityConflictReason.SelfAction => ConflictWith(SelfActionError, "self_action"),
            IdentityConflictReason.LastAdmin => ConflictWith(lastAdminError ?? "The last SystemAdmin cannot be changed.", "last_admin"),
            IdentityConflictReason.OwnsCatalog => ConflictWith(OwnsCatalogError, "owns_catalog"),
            _ => ConflictWith(IdentityExistsError, "identity_exists")
        };
    }

    private ObjectResult ConflictWith(string error, string code) => Conflict(new { error, code });

    private IActionResult ProtectedConflict(IdentityProtectedException exception)
    {
        logger.LogWarning(exception, "Protected identity mutation rejected.");
        return Conflict(new { error = ProtectedIdentityError, code = "protected" });
    }

    private IActionResult InvariantFailure(IdentityInvariantViolationException exception)
    {
        logger.LogCritical(exception, "Identity administration mutation required recovery.");
        return StatusCode(503, new { error = "Identity administration could not verify the SystemAdmin safety invariant." });
    }

    private IActionResult ConfigurationFailure(IdentityConfigurationException exception)
    {
        logger.LogError(exception, "Identity administration configuration failure.");
        return StatusCode(500, new { error = "Identity administration is not configured correctly." });
    }

    private IActionResult UpstreamUnavailable(IdentityUpstreamUnavailableException exception)
    {
        logger.LogWarning(exception, "Identity administration upstream unavailable.");
        return StatusCode(503, new { error = "Identity administration is unavailable." });
    }

    private IDisposable? BeginMutationScope(string targetUserId, string action) => logger.BeginScope(
        new Dictionary<string, object?>
        {
            ["ActorUserId"] = ControllerContext.HttpContext?.User.FindFirst("sub")?.Value ?? "unknown",
            ["TargetUserId"] = targetUserId,
            ["Action"] = action,
            ["CorrelationId"] = ControllerContext.HttpContext?.TraceIdentifier ?? "unavailable"
        });

    private IActionResult MutationUnavailable(Exception exception, string error)
    {
        logger.LogWarning(exception, "Identity administration distributed lock unavailable.");
        if (ControllerContext.HttpContext is not null) Response.Headers.RetryAfter = "5";
        return StatusCode(503, new { error });
    }
}

public sealed record UpdateIdentityStatus(bool Enabled);
public sealed record UpdateSystemAdminRole(bool SystemAdmin);
