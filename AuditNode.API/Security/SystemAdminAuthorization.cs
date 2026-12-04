using AuditNode.Infrastructure.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;

namespace AuditNode.API.Security;

/// <summary>
/// Requires the caller to hold the SystemAdmin role <em>right now</em>.
///
/// The role claim inside a JWT is a snapshot taken when the token was issued. Checking that
/// claim lets a demoted administrator keep administrative access until the token expires, which
/// is exactly the window an attacker wants after being noticed. This requirement resolves the
/// user and asks the role store instead, so a demotion applies on the very next request.
/// </summary>
public sealed class SystemAdminRequirement : IAuthorizationRequirement;

public sealed class SystemAdminRequirementHandler(UserManager<AppUser> userManager)
    : AuthorizationHandler<SystemAdminRequirement>
{
    public const string SystemAdminRole = "SystemAdmin";

    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        SystemAdminRequirement requirement)
    {
        var userId = context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(userId)) return;

        var user = await userManager.FindByIdAsync(userId);
        if (user is null) return;

        if (await userManager.IsInRoleAsync(user, SystemAdminRole))
            context.Succeed(requirement);
    }
}
