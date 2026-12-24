using System.Security.Claims;
using System.Text.Json;
using AuditNode.API.Controllers;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AuditNode.Tests.Controllers;

/// <summary>
/// The controller side of the user administration rules: the stable code beside every 409, the
/// audit scope a create and an edit record, and the responses the edit route declares for the
/// OpenAPI document. The service itself is mocked; the rules it enforces are covered by the
/// HTTP and PostgreSQL suites.
/// </summary>
public sealed class AdminUsersConflictAndAuditTests
{
    [Theory]
    [InlineData("status", IdentityConflictReason.SelfAction, "self_action")]
    [InlineData("roles", IdentityConflictReason.SelfAction, "self_action")]
    [InlineData("delete", IdentityConflictReason.SelfAction, "self_action")]
    [InlineData("status", IdentityConflictReason.LastAdmin, "last_admin")]
    [InlineData("roles", IdentityConflictReason.LastAdmin, "last_admin")]
    [InlineData("delete", IdentityConflictReason.LastAdmin, "last_admin")]
    [InlineData("delete", IdentityConflictReason.OwnsCatalog, "owns_catalog")]
    [InlineData("create", IdentityConflictReason.IdentityExists, "identity_exists")]
    [InlineData("update", IdentityConflictReason.IdentityExists, "identity_exists")]
    public async Task A_conflict_reports_its_reason_as_a_stable_code(string action, IdentityConflictReason reason, string code)
    {
        var identity = new Mock<IIdentityAdminService>();
        var conflict = new IdentityConflictException(reason);
        switch (action)
        {
            case "status":
                identity.Setup(x => x.SetEnabledAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(conflict);
                break;
            case "roles":
                identity.Setup(x => x.SetSystemAdminAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(conflict);
                break;
            case "delete":
                identity.Setup(x => x.DeleteUserAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(conflict);
                break;
            case "update":
                identity.Setup(x => x.UpdateUserAsync(It.IsAny<string>(), It.IsAny<UpdateIdentityAdminUserDto>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(conflict);
                break;
            default:
                identity.Setup(x => x.CreateUserAsync(It.IsAny<CreateIdentityAdminUserDto>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(conflict);
                break;
        }
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = action switch
        {
            "status" => await controller.Status("target", new UpdateIdentityStatus(false), default),
            "roles" => await controller.Roles("target", new UpdateSystemAdminRole(false), default),
            "delete" => await controller.Delete("target", default),
            "update" => await controller.Update("target", new UpdateIdentityAdminUserDto("name", "name@example.test"), default),
            _ => await controller.Create(new CreateIdentityAdminUserDto("name", "name@example.test", "Sup3rSecret!pass", true), default),
        };

        var body = ConflictBody(result.Should().BeOfType<ConflictObjectResult>().Subject);
        body.Code.Should().Be(code);
        body.Error.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("status", "The last SystemAdmin cannot be disabled.")]
    [InlineData("roles", "The last SystemAdmin cannot be revoked.")]
    [InlineData("delete", "The last SystemAdmin cannot be deleted.")]
    public async Task A_last_administrator_conflict_keeps_its_sentence(string action, string sentence)
    {
        var identity = new Mock<IIdentityAdminService>();
        var conflict = new IdentityConflictException(IdentityConflictReason.LastAdmin);
        if (action == "status")
            identity.Setup(x => x.SetEnabledAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(conflict);
        if (action == "roles")
            identity.Setup(x => x.SetSystemAdminAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(conflict);
        if (action == "delete")
            identity.Setup(x => x.DeleteUserAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(conflict);
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var result = action switch
        {
            "status" => await controller.Status("target", new UpdateIdentityStatus(false), default),
            "roles" => await controller.Roles("target", new UpdateSystemAdminRole(false), default),
            _ => await controller.Delete("target", default),
        };

        ConflictBody(result.Should().BeOfType<ConflictObjectResult>().Subject).Error.Should().Be(sentence);
    }

    [Fact]
    public async Task Creating_with_the_role_records_an_audit_scope_and_logs_neither_password_nor_email()
    {
        const string email = "audit-created@example.test";
        const string password = "Sup3rSecret!pass";
        var identity = new Mock<IIdentityAdminService>();
        identity.Setup(x => x.CreateUserAsync(It.IsAny<CreateIdentityAdminUserDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("created-id");
        var logger = new CapturingLogger<AdminUsersController>();
        var controller = WithRequest(new AdminUsersController(identity.Object, logger), "actor-id");

        var result = await controller.Create(
            new CreateIdentityAdminUserDto("audit-created", email, password, SystemAdmin: true), default);

        result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(201);
        var scope = logger.Scopes.Should().ContainSingle().Subject;
        scope["ActorUserId"].Should().Be("actor-id");
        scope["TargetUserId"].Should().Be("created-id");
        scope["Action"].Should().Be("create_identity");
        scope["CorrelationId"].Should().Be("correlation-1");
        logger.Messages.Should().Contain(message => message.Contains("SystemAdmin=True", StringComparison.Ordinal));
        logger.Messages.Should().NotContain(message =>
            message.Contains(email, StringComparison.Ordinal) || message.Contains(password, StringComparison.Ordinal));
        scope.Values.Should().NotContain(value =>
            value != null && ((value.ToString() ?? string.Empty).Contains(email, StringComparison.Ordinal) ||
                              (value.ToString() ?? string.Empty).Contains(password, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Editing_records_an_audit_scope_and_logs_no_email()
    {
        const string email = "audit-edited@example.test";
        var identity = new Mock<IIdentityAdminService>();
        identity.Setup(x => x.UpdateUserAsync("edit-target", It.IsAny<UpdateIdentityAdminUserDto>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var logger = new CapturingLogger<AdminUsersController>();
        var controller = WithRequest(new AdminUsersController(identity.Object, logger), "actor-id");

        var result = await controller.Update(
            "edit-target", new UpdateIdentityAdminUserDto("audit-edited", email), default);

        result.Should().BeOfType<NoContentResult>();
        var scope = logger.Scopes.Should().ContainSingle().Subject;
        scope["ActorUserId"].Should().Be("actor-id");
        scope["TargetUserId"].Should().Be("edit-target");
        scope["Action"].Should().Be("update_identity");
        logger.Messages.Should().Contain(message => message.Contains("edit completed", StringComparison.Ordinal));
        logger.Messages.Should().NotContain(message => message.Contains(email, StringComparison.Ordinal));
        scope.Values.Should().NotContain(value =>
            value != null && (value.ToString() ?? string.Empty).Contains(email, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Editing_an_account_without_a_username_or_email_answers_400_per_field()
    {
        var identity = new Mock<IIdentityAdminService>();
        var controller = new AdminUsersController(identity.Object, NullLogger<AdminUsersController>.Instance);

        var missingUsername = await controller.Update("target", new UpdateIdentityAdminUserDto(" ", "name@example.test"), default);
        var missingEmail = await controller.Update("target", new UpdateIdentityAdminUserDto("name", " "), default);

        FieldErrors(missingUsername).Should().Contain("username");
        FieldErrors(missingEmail).Should().Contain("email");
        identity.Verify(
            x => x.UpdateUserAsync(It.IsAny<string>(), It.IsAny<UpdateIdentityAdminUserDto>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public void ApiExplorer_describes_the_edit_route_with_its_statuses_and_no_200()
    {
        var responses = Describe(nameof(AdminUsersController), nameof(AdminUsersController.Update));

        responses.Should().Contain(response => response == StatusCodes.Status204NoContent);
        responses.Should().Contain(response => response == StatusCodes.Status400BadRequest);
        responses.Should().Contain(response => response == StatusCodes.Status404NotFound);
        responses.Should().Contain(response => response == StatusCodes.Status409Conflict);
        responses.Should().NotContain(response => response == StatusCodes.Status200OK);
    }

    private static AdminUsersController WithRequest(AdminUsersController controller, string actorUserId)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", actorUserId)], "test")),
                TraceIdentifier = "correlation-1",
            },
        };
        return controller;
    }

    private static (string? Error, string? Code) ConflictBody(ConflictObjectResult conflict)
    {
        var json = JsonSerializer.SerializeToElement(
            conflict.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return (
            json.TryGetProperty("error", out var error) ? error.GetString() : null,
            json.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    private static IEnumerable<string> FieldErrors(IActionResult result)
    {
        var problem = result.Should().BeOfType<BadRequestObjectResult>().Subject
            .Value.Should().BeOfType<ValidationProblemDetails>().Subject;
        return problem.Errors.Keys;
    }

    private static IReadOnlyList<int> Describe(string controller, string action)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddApplicationPart(typeof(AdminUsersController).Assembly);
        using var provider = services.BuildServiceProvider();
        var description = provider.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items
            .SelectMany(group => group.Items)
            .Single(item =>
                item.ActionDescriptor.RouteValues["controller"] == controller.Replace("Controller", string.Empty) &&
                item.ActionDescriptor.RouteValues["action"] == action);

        return description.SupportedResponseTypes.Select(response => response.StatusCode).ToList();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public List<IReadOnlyDictionary<string, object?>> Scopes { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                Scopes.Add(pairs.ToDictionary(pair => pair.Key, pair => pair.Value));
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
