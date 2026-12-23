using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AuditNode.API.Controllers;

[Authorize]
[ApiController]
[Route("api/v1/auth")]
public sealed class AuthController : ControllerBase
{
    private const string RefreshCookieName = "auditnode.refresh_token";
    private const string RefreshCookiePath = "/api/v1/auth";
    private readonly IIdentityAuthService _identityAuthService;

    public AuthController(IIdentityAuthService identityAuthService)
    {
        _identityAuthService = identityAuthService;
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("login")]
    public async Task<IActionResult> Login(
        [FromBody] LoginRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
        {
            return BadRequest(new { error = "Username and password are required." });
        }

        try
        {
            // The address travels with the attempt: throttling is per (address, username), not
            // per account, so a stranger cannot lock the real user out.
            var clientAddress = HttpContext.Connection.RemoteIpAddress?.ToString();
            var tokens = await _identityAuthService.LoginAsync(request, clientAddress, cancellationToken);
            SetRefreshCookie(tokens.RefreshToken, tokens.RefreshExpiresIn);
            return Ok(new AuthenticationResponseDto
            {
                AccessToken = tokens.AccessToken,
                ExpiresIn = tokens.ExpiresIn
            });
        }
        catch (IdentityThrottledException exception)
        {
            Response.Headers.RetryAfter = ((int)Math.Ceiling(exception.RetryAfter.TotalSeconds)).ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "Too many failed sign-in attempts. Try again later." });
        }
        catch (IdentityAuthenticationException)
        {
            return Unauthorized(new { error = "Invalid username or password." });
        }
        catch (IdentityConfigurationException)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                new { error = "Authentication service is not configured." });
        }
        catch (IdentityUpstreamUnavailableException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "Authentication service is unavailable." });
        }
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("register")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    public async Task<IActionResult> Register(
        [FromBody] RegisterRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Username) ||
            string.IsNullOrWhiteSpace(request.Email) ||
            string.IsNullOrWhiteSpace(request.Password))
        {
            return BadRequest(new { error = "Username, email, and password are required." });
        }

        try
        {
            await _identityAuthService.RegisterAsync(request, cancellationToken);
            return StatusCode(StatusCodes.Status201Created);
        }
        catch (IdentityConflictException)
        {
            return Conflict(new { error = "Username or email already exists." });
        }
        catch (IdentityValidationException exception)
        {
            // 400 with the field map: the client shows the message next to the offending input
            // instead of a generic "registration failed".
            return ValidationProblem(new ValidationProblemDetails(
                exception.Errors.ToDictionary(pair => pair.Key, pair => pair.Value)));
        }
        catch (IdentityConfigurationException)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                new { error = "Authentication service is not configured." });
        }
        catch (IdentityUpstreamUnavailableException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "Authentication service is unavailable." });
        }
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(CancellationToken cancellationToken)
    {
        if (!Request.Cookies.TryGetValue(RefreshCookieName, out var refreshToken) ||
            string.IsNullOrWhiteSpace(refreshToken))
        {
            return Unauthorized(new { error = "Refresh session is missing." });
        }

        try
        {
            var tokens = await _identityAuthService.RefreshAsync(refreshToken, cancellationToken);
            SetRefreshCookie(tokens.RefreshToken, tokens.RefreshExpiresIn);
            return Ok(new RefreshResponseDto
            {
                AccessToken = tokens.AccessToken,
                ExpiresIn = tokens.ExpiresIn
            });
        }
        catch (IdentityAuthenticationException)
        {
            ExpireRefreshCookie();
            return Unauthorized(new { error = "Refresh session is invalid." });
        }
        catch (IdentityConfigurationException)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                new { error = "Authentication service is not configured." });
        }
        catch (IdentityUpstreamUnavailableException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "Authentication service is unavailable." });
        }
    }

    [AllowAnonymous]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        try
        {
            if (Request.Cookies.TryGetValue(RefreshCookieName, out var refreshToken) &&
                !string.IsNullOrWhiteSpace(refreshToken))
            {
                await _identityAuthService.LogoutAsync(refreshToken, cancellationToken);
            }
        }
        catch (IdentityAuthenticationException)
        {
            // Already-invalid sessions are a no-op; the cookie is cleared either way.
        }
        catch (IdentityUpstreamUnavailableException)
        {
            // Logout stays locally effective if the identity store is unavailable.
        }
        catch (IdentityConfigurationException)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                new { error = "Authentication service is not configured." });
        }
        finally
        {
            ExpireRefreshCookie();
        }

        return NoContent();
    }

    [HttpGet("me")]
    public IActionResult Me() => Ok(_identityAuthService.GetCurrentUser(User));

    private void SetRefreshCookie(string refreshToken, int refreshExpiresIn)
    {
        Response.Cookies.Append(RefreshCookieName, refreshToken, CookieOptions(
            TimeSpan.FromSeconds(Math.Max(refreshExpiresIn, 1))));
    }

    private void ExpireRefreshCookie()
    {
        Response.Cookies.Delete(RefreshCookieName, CookieOptions(TimeSpan.Zero));
    }

    private static CookieOptions CookieOptions(TimeSpan maxAge) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.None,
        Path = RefreshCookiePath,
        IsEssential = true,
        MaxAge = maxAge
    };
}
