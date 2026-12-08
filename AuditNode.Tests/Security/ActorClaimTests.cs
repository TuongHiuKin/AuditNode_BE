using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AuditNode.Tests.Security;

/// <summary>
/// Which claim name carries the caller's id after token validation.
///
/// The per-user rate limits read the id off the principal. Whether the inbound <c>sub</c> is still
/// called <c>sub</c> or has been renamed to <see cref="ClaimTypes.NameIdentifier"/> depends on the
/// handler's claim mapping, and code that reads only one of the two names silently finds nothing
/// under the other. These tests establish which name is present in each configuration, so the
/// reader in production is chosen against a measurement rather than an assumption.
///
/// The production reader is internal to the API project, and what is under test is the claim name
/// rather than the class, so the rule is restated here and kept in step with it.
/// </summary>
public sealed class ActorClaimTests
{
    private const string Issuer = "auditnode-tests";
    private const string Audience = "auditnode-api";
    private const string SigningKey = "test-signing-key-long-enough-for-hmac-sha256-000000";

    private static string? ReadAsProductionDoes(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value;

    private static string IssueAccessToken(string userId)
    {
        var handler = new JsonWebTokenHandler();
        return handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Subject = new ClaimsIdentity(
            [
                new Claim("sub", userId),
                new Claim(ClaimTypes.Name, "someone"),
            ]),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)),
                SecurityAlgorithms.HmacSha256),
        });
    }

    /// <summary>
    /// The principal as the application receives it, with claim mapping set explicitly so the test
    /// states its configuration instead of inheriting one.
    /// </summary>
    private static ClaimsPrincipal PrincipalAfterValidation(string userId, bool mapInboundClaims)
    {
        var token = IssueAccessToken(userId);
        var parameters = new TokenValidationParameters
        {
            ValidIssuer = Issuer,
            ValidAudience = Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)),
            NameClaimType = ClaimTypes.Name,
            RoleClaimType = ClaimTypes.Role,
        };

        var handler = new JsonWebTokenHandler { MapInboundClaims = mapInboundClaims };
        var result = handler.ValidateTokenAsync(token, parameters).GetAwaiter().GetResult();
        Assert.True(result.IsValid, "precondition: the token validates");
        return new ClaimsPrincipal(result.ClaimsIdentity);
    }

    /// <summary>
    /// With mapping on, the id is only reachable under the mapped name; a lookup by the literal name
    /// alone returns nothing.
    /// </summary>
    [Fact]
    public void Mapping_on_moves_the_id_to_the_mapped_claim()
    {
        var user = PrincipalAfterValidation("user-123", mapInboundClaims: true);

        Assert.Null(user.FindFirst("sub"));
        Assert.Equal("user-123", user.FindFirst(ClaimTypes.NameIdentifier)?.Value);
        Assert.Equal("user-123", ReadAsProductionDoes(user));
    }

    /// <summary>
    /// With mapping off, the token keeps its own claim name and there is no mapped claim. The
    /// reader has to work here too, or turning the setting off would break it.
    /// </summary>
    [Fact]
    public void Mapping_off_keeps_the_literal_claim()
    {
        var user = PrincipalAfterValidation("user-456", mapInboundClaims: false);

        Assert.Equal("user-456", user.FindFirst("sub")?.Value);
        Assert.Equal("user-456", ReadAsProductionDoes(user));
    }

    /// <summary>
    /// The reader consults both names, so it is correct under either configuration.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_reader_finds_the_id_under_either_configuration(bool mapInboundClaims)
    {
        var user = PrincipalAfterValidation("user-789", mapInboundClaims);

        Assert.Equal("user-789", ReadAsProductionDoes(user));
    }

    /// <summary>
    /// No identifier at all: the callers have their own fallback and must not receive an exception.
    /// </summary>
    [Fact]
    public void The_reader_returns_null_when_there_is_no_identifier()
    {
        Assert.Null(ReadAsProductionDoes(new ClaimsPrincipal(new ClaimsIdentity())));
    }
}
