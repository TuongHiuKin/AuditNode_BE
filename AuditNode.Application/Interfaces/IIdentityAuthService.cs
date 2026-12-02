using System.Security.Claims;
using AuditNode.Application.DTOs;

namespace AuditNode.Application.Interfaces;

public interface IIdentityAuthService
{
    /// <param name="clientAddress">The caller's address, used to throttle failures per pair
    /// rather than per account, so one address cannot lock out the real user.</param>
    Task<IdentityTokenSet> LoginAsync(LoginRequestDto request, string? clientAddress = null, CancellationToken cancellationToken = default);
    Task RegisterAsync(RegisterRequestDto request, CancellationToken cancellationToken = default);
    Task<IdentityTokenSet> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default);
    Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default);
    CurrentUserDto GetCurrentUser(ClaimsPrincipal principal);
}
