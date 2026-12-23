using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Identity;
using AuditNode.Infrastructure.Security;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Moq;
using Npgsql;
using Xunit;

namespace AuditNode.Tests.Services;

/// <summary>
/// The administration paths of the identity service that the HTTP and database suites cannot
/// drive to a refusal on demand: a role grant that fails after the account row exists, and a
/// unique index that refuses a write the duplicate check let through. The store is mocked here
/// on purpose; the real store is exercised by the integration suites.
/// </summary>
public sealed class IdentityAuthServiceAdministrationTests
{
    private const string Password = "Sup3rSecret!pass";

    [Fact]
    public async Task Creating_an_administrator_grants_the_role_to_the_new_account()
    {
        var harness = new Harness();
        AppUser? created = null;
        harness.Users.Setup(m => m.CreateAsync(It.IsAny<AppUser>(), Password))
            .Callback<AppUser, string>((user, _) => created = user)
            .ReturnsAsync(IdentityResult.Success);
        harness.Users.Setup(m => m.AddToRoleAsync(It.IsAny<AppUser>(), IdentityAuthService.SystemAdminRole))
            .ReturnsAsync(IdentityResult.Success);

        var id = await harness.Service.CreateUserAsync(
            new CreateIdentityAdminUserDto("new-admin", "new-admin@example.test", Password, SystemAdmin: true));

        id.Should().Be(created!.Id);
        harness.Users.Verify(m => m.AddToRoleAsync(created, IdentityAuthService.SystemAdminRole), Times.Once);
        harness.Users.Verify(m => m.DeleteAsync(It.IsAny<AppUser>()), Times.Never);
    }

    [Fact]
    public async Task Creating_a_normal_user_does_not_grant_a_role()
    {
        var harness = new Harness();
        harness.Users.Setup(m => m.CreateAsync(It.IsAny<AppUser>(), Password)).ReturnsAsync(IdentityResult.Success);

        await harness.Service.CreateUserAsync(
            new CreateIdentityAdminUserDto("plain-user", "plain-user@example.test", Password));

        harness.Users.Verify(m => m.AddToRoleAsync(It.IsAny<AppUser>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Creating_an_administrator_removes_the_account_when_the_role_grant_is_refused()
    {
        var harness = new Harness();
        AppUser? created = null;
        harness.Users.Setup(m => m.CreateAsync(It.IsAny<AppUser>(), Password))
            .Callback<AppUser, string>((user, _) => created = user)
            .ReturnsAsync(IdentityResult.Success);
        harness.Users.Setup(m => m.AddToRoleAsync(It.IsAny<AppUser>(), IdentityAuthService.SystemAdminRole))
            .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "RoleGrantRefused", Description = "Role grant refused." }));

        var act = () => harness.Service.CreateUserAsync(
            new CreateIdentityAdminUserDto("half-admin", "half-admin@example.test", Password, SystemAdmin: true));

        await act.Should().ThrowAsync<IdentityInvariantViolationException>();
        harness.Users.Verify(m => m.DeleteAsync(created!), Times.Once, "the account must not outlive a role it never received");
    }

    [Fact]
    public async Task Creating_an_administrator_removes_the_account_when_the_role_grant_throws()
    {
        var harness = new Harness();
        AppUser? created = null;
        harness.Users.Setup(m => m.CreateAsync(It.IsAny<AppUser>(), Password))
            .Callback<AppUser, string>((user, _) => created = user)
            .ReturnsAsync(IdentityResult.Success);
        harness.Users.Setup(m => m.AddToRoleAsync(It.IsAny<AppUser>(), IdentityAuthService.SystemAdminRole))
            .ThrowsAsync(new InvalidOperationException("Role SYSTEMADMIN does not exist."));

        var act = () => harness.Service.CreateUserAsync(
            new CreateIdentityAdminUserDto("half-admin-throws", "half-admin-throws@example.test", Password, SystemAdmin: true));

        var thrown = (await act.Should().ThrowAsync<IdentityInvariantViolationException>()).Which;
        thrown.InnerException.Should().BeOfType<InvalidOperationException>();
        harness.Users.Verify(m => m.DeleteAsync(created!), Times.Once, "the account must not outlive a role it never received");
    }

    [Fact]
    public async Task Editing_assigns_both_fields_and_saves_once_without_rotating_the_security_stamp()
    {
        var harness = new Harness();
        var user = User("target", "before", "before@example.test");
        harness.Users.Setup(m => m.FindByIdAsync("target")).ReturnsAsync(user);
        harness.Users.Setup(m => m.UpdateAsync(user)).ReturnsAsync(IdentityResult.Success);

        await harness.Service.UpdateUserAsync("target", new UpdateIdentityAdminUserDto("after", "after@example.test"));

        user.UserName.Should().Be("after");
        user.Email.Should().Be("after@example.test");
        user.SecurityStamp.Should().Be("stamp-1");
        harness.Users.Verify(m => m.UpdateAsync(user), Times.Once);
        harness.Users.Verify(m => m.UpdateSecurityStampAsync(It.IsAny<AppUser>()), Times.Never);
        harness.Users.Verify(m => m.SetUserNameAsync(It.IsAny<AppUser>(), It.IsAny<string>()), Times.Never);
        harness.Users.Verify(m => m.SetEmailAsync(It.IsAny<AppUser>(), It.IsAny<string>()), Times.Never);
        harness.RefreshTokens.Verify(
            m => m.RevokeAllForUserAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Editing_to_a_name_taken_while_the_request_ran_is_a_conflict_not_a_server_error()
    {
        var harness = new Harness();
        var user = User("target", "before", "before@example.test");
        harness.Users.Setup(m => m.FindByIdAsync("target")).ReturnsAsync(user);
        harness.Users.Setup(m => m.UpdateAsync(user)).ThrowsAsync(new DbUpdateException(
            "An error occurred while saving the entity changes.",
            new PostgresException(
                "duplicate key value violates unique constraint",
                severity: "ERROR",
                invariantSeverity: "ERROR",
                sqlState: PostgresErrorCodes.UniqueViolation)));

        var act = () => harness.Service.UpdateUserAsync(
            "target", new UpdateIdentityAdminUserDto("taken-in-between", "new@example.test"));

        var conflict = (await act.Should().ThrowAsync<IdentityConflictException>()).Which;
        conflict.Reason.Should().Be(IdentityConflictReason.IdentityExists);
    }

    [Fact]
    public async Task Editing_with_an_invalid_username_answers_with_a_username_field_error()
    {
        var harness = new Harness();
        var user = User("target", "before", "before@example.test");
        harness.Users.Setup(m => m.FindByIdAsync("target")).ReturnsAsync(user);
        harness.Users.Setup(m => m.UpdateAsync(user)).ReturnsAsync(IdentityResult.Failed(
            new IdentityError { Code = "InvalidUserName", Description = "Username 'bad name!' is invalid." }));

        var act = () => harness.Service.UpdateUserAsync(
            "target", new UpdateIdentityAdminUserDto("bad name!", "new@example.test"));

        var validation = (await act.Should().ThrowAsync<IdentityValidationException>()).Which;
        validation.Errors.Should().ContainKey("username");
    }

    private static AppUser User(string id, string username, string email) => new()
    {
        Id = id,
        UserName = username,
        Email = email,
        EmailConfirmed = true,
        SecurityStamp = "stamp-1",
    };

    private sealed class Harness
    {
        public Mock<UserManager<AppUser>> Users { get; }
        public Mock<RoleManager<IdentityRole>> Roles { get; }
        public Mock<IRefreshTokenStore> RefreshTokens { get; }
        public IdentityAuthService Service { get; }

        public Harness()
        {
            Users = new Mock<UserManager<AppUser>>(
                new Mock<IUserStore<AppUser>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);
            Roles = new Mock<RoleManager<IdentityRole>>(
                new Mock<IRoleStore<IdentityRole>>().Object, null!, null!, null!, null!);
            Roles.Setup(m => m.RoleExistsAsync(IdentityAuthService.SystemAdminRole)).ReturnsAsync(true);
            Users.Setup(m => m.DeleteAsync(It.IsAny<AppUser>())).ReturnsAsync(IdentityResult.Success);
            RefreshTokens = new Mock<IRefreshTokenStore>();

            var options = new DbContextOptionsBuilder<AuditDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;

            Service = new IdentityAuthService(
                Users.Object,
                Roles.Object,
                Mock.Of<IIdentityTokenIssuer>(),
                RefreshTokens.Object,
                Mock.Of<ISystemAdminMutationLock>(),
                new SignInThrottle(TimeProvider.System),
                new AuditDbContext(options),
                Mock.Of<ICurrentUserService>());
        }
    }
}
