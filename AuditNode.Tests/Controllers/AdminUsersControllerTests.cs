using System.Text.Json;
using AuditNode.API.Controllers;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AuditNode.Tests.Controllers;

public class AdminUsersControllerTests
{
    [Fact]
    public void Controller_requires_SystemAdmin_policy() =>
        typeof(AdminUsersController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>()
            .Should().ContainSingle(x => x.Policy == "SystemAdminOnly");

    /// <summary>
    /// An unknown id is a missing resource. Before this, the service threw an authentication
    /// exception that the controller did not catch, so the request surfaced as a 500.
    /// </summary>
    [Fact]
    public async Task Status_returns_404_when_the_user_does_not_exist()
    {
        var identity = new Mock<IIdentityAdminService>();
        identity.Setup(x => x.SetEnabledAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IdentityAuthenticationException());
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = await controller.Status(Guid.NewGuid().ToString(), new UpdateIdentityStatus(false), default);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Roles_returns_404_when_the_user_does_not_exist()
    {
        var identity = new Mock<IIdentityAdminService>();
        identity.Setup(x => x.SetSystemAdminAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IdentityAuthenticationException());
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = await controller.Roles(Guid.NewGuid().ToString(), new UpdateSystemAdminRole(true), default);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    /// <summary>
    /// A weak password must answer 400 with the offending field named, not 500 and not a bare
    /// "invalid request".
    /// </summary>
    [Fact]
    public async Task Create_maps_identity_validation_to_a_400_with_field_errors()
    {
        var identity = new Mock<IIdentityAdminService>();
        identity.Setup(x => x.CreateUserAsync(It.IsAny<CreateIdentityAdminUserDto>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IdentityValidationException(new Dictionary<string, string[]>
            {
                ["password"] = ["Passwords must be at least 8 characters."],
            }));
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = await controller.Create(new("user", "user@example.com", "short"), default);

        var bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        bad.StatusCode.Should().Be(400);
        var problem = bad.Value.Should().BeOfType<ValidationProblemDetails>().Subject;
        problem.Errors.Should().ContainKey("password");
    }

    [Fact]
    public async Task Create_maps_identity_conflict_without_exposing_upstream_details()
    {
        var identity = new Mock<IIdentityAdminService>();
        identity.Setup(x => x.CreateUserAsync(It.IsAny<CreateIdentityAdminUserDto>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IdentityConflictException());
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = await controller.Create(new("user", "user@example.com", "password"), default);

        result.Should().BeOfType<ConflictObjectResult>();
    }

    [Fact]
    public async Task Roles_maps_last_admin_protection_to_conflict()
    {
        var identity = new Mock<IIdentityAdminService>();
        identity.Setup(x => x.SetSystemAdminAsync("last-admin", false, It.IsAny<CancellationToken>())).ThrowsAsync(new IdentityConflictException());
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = await controller.Roles("last-admin", new(false), default);

        result.Should().BeOfType<ConflictObjectResult>();
    }

    [Fact]
    public async Task Status_rejects_whitespace_identifier_without_calling_identity_service()
    {
        var identity = new Mock<IIdentityAdminService>();
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = await controller.Status(" ", new(true), default);

        result.Should().BeOfType<BadRequestResult>();
        identity.Verify(x => x.SetEnabledAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("conflict", 409)]
    [InlineData("configuration", 500)]
    [InlineData("upstream", 503)]
    [InlineData("busy", 503)]
    [InlineData("invariant", 503)]
    public async Task Status_normalizes_identity_failures(string failure, int expectedStatus)
    {
        var identity = new Mock<IIdentityAdminService>();
        Exception exception = failure switch
        {
            "conflict" => new IdentityConflictException(),
            "configuration" => new IdentityConfigurationException(),
            "busy" => new IdentityMutationLockUnavailableException(),
            "invariant" => new IdentityInvariantViolationException(),
            _ => new IdentityUpstreamUnavailableException()
        };
        identity.Setup(x => x.SetEnabledAsync("user-id", false, It.IsAny<CancellationToken>())).ThrowsAsync(exception);
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = await controller.Status("user-id", new(false), default);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(expectedStatus);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("invariant")]
    public async Task Roles_maps_distributed_invariant_failures_to_service_unavailable(string failure)
    {
        var identity = new Mock<IIdentityAdminService>();
        var exception = failure == "busy"
            ? (Exception)new IdentityMutationLockUnavailableException()
            : new IdentityInvariantViolationException();
        identity.Setup(x => x.SetSystemAdminAsync("user-id", false, It.IsAny<CancellationToken>())).ThrowsAsync(exception);
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = await controller.Roles("user-id", new(false), default);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
    }

    [Fact]
    public async Task Status_maps_break_glass_protection_to_conflict()
    {
        var identity = new Mock<IIdentityAdminService>();
        identity.Setup(x => x.SetEnabledAsync("break-glass", false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IdentityProtectedException());
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = await controller.Status("break-glass", new(false), default);

        result.Should().BeAssignableTo<ConflictObjectResult>();
    }

    /// <summary>
    /// A 409 names what refused it, so a client can tell "the last administrator" from "the own
    /// account" without matching on the sentence. The protected identity cannot be reached
    /// through a request, so the mapping is pinned here.
    /// </summary>
    [Theory]
    [InlineData("status")]
    [InlineData("roles")]
    [InlineData("delete")]
    public async Task A_protected_identity_conflict_carries_the_protected_code(string action)
    {
        var identity = new Mock<IIdentityAdminService>();
        identity.Setup(x => x.SetEnabledAsync("break-glass", false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IdentityProtectedException());
        identity.Setup(x => x.SetSystemAdminAsync("break-glass", false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IdentityProtectedException());
        identity.Setup(x => x.DeleteUserAsync("break-glass", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IdentityProtectedException());
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = action switch
        {
            "status" => await controller.Status("break-glass", new UpdateIdentityStatus(false), default),
            "roles" => await controller.Roles("break-glass", new UpdateSystemAdminRole(false), default),
            _ => await controller.Delete("break-glass", default),
        };

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        var body = ConflictBody(conflict);
        body.Error.Should().NotBeNullOrWhiteSpace();
        body.Code.Should().Be("protected");
    }

    private static (string? Error, string? Code) ConflictBody(ConflictObjectResult conflict)
    {
        var json = JsonSerializer.SerializeToElement(
            conflict.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return (
            json.TryGetProperty("error", out var error) ? error.GetString() : null,
            json.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

}
