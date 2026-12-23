using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Identity;
using AuditNode.Infrastructure.Security;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AuditNode.Tests.Services;

/// <summary>
/// One enabled administrator always remains, proved against a real PostgreSQL with the real
/// identity service: for locking, for demoting, for deleting, and for two administrators who act
/// on each other at the same time. The last one only holds because the mutations share a lock,
/// so the concurrent case is the one a fake store cannot show.
/// </summary>
[Trait("Category", "PostgreSQL")]
[Collection(PostgreSqlCollection.Name)]
public sealed class PostgresLastAdministratorProtectionTests(PostgreSqlDatabaseFixture database)
{
    private const string Password = "Sup3rSecret!pass";
    private const string SigningKey = "be153-last-administrator-test-signing-key";

    [PostgresIntegrationFact]
    public async Task The_last_enabled_administrator_cannot_be_locked_demoted_or_deleted()
    {
        await using var provider = BuildProvider(database.ConnectionString);
        var target = await CreateAdministratorAsync(provider, "last-admin");
        var actor = await CreateUserAsync(provider, "last-admin-actor");
        await DemoteOtherAdministratorsAsync(provider, target);

        var locked = await AttemptAsync(provider, actor, service => service.SetEnabledAsync(target, enabled: false));
        var demoted = await AttemptAsync(provider, actor, service => service.SetSystemAdminAsync(target, enabled: false));
        var deleted = await AttemptAsync(provider, actor, service => service.DeleteUserAsync(target));

        locked.Should().BeOfType<IdentityConflictException>("the last enabled administrator cannot be locked");
        demoted.Should().BeOfType<IdentityConflictException>("the last enabled administrator cannot be demoted");
        deleted.Should().BeOfType<IdentityConflictException>("the last enabled administrator cannot be deleted");

        await using var verify = provider.CreateAsyncScope();
        var users = verify.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var survivor = await users.FindByIdAsync(target);
        survivor.Should().NotBeNull();
        survivor!.IsDisabled.Should().BeFalse();
        (await users.IsInRoleAsync(survivor, IdentityAuthService.SystemAdminRole)).Should().BeTrue();
    }

    [PostgresIntegrationFact]
    public async Task Two_administrators_acting_on_each_other_at_the_same_time_leave_one_enabled_administrator()
    {
        await using var provider = BuildProvider(database.ConnectionString);
        var first = await CreateAdministratorAsync(provider, "race-first");
        var second = await CreateAdministratorAsync(provider, "race-second");
        await DemoteOtherAdministratorsAsync(provider, first, second);

        var outcomes = await Task.WhenAll(
            Task.Run(() => AttemptAsync(provider, second, service => service.SetEnabledAsync(first, enabled: false))),
            Task.Run(() => AttemptAsync(provider, first, service => service.SetEnabledAsync(second, enabled: false))));

        outcomes.Count(outcome => outcome is null).Should().Be(1, "exactly one of the two simultaneous locks may win");
        outcomes.Count(outcome => outcome is IdentityConflictException)
            .Should().Be(1, "the other request must be refused rather than leave the system without an administrator");

        await using var verify = provider.CreateAsyncScope();
        var users = verify.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var firstAfter = await users.FindByIdAsync(first);
        var secondAfter = await users.FindByIdAsync(second);
        firstAfter.Should().NotBeNull();
        secondAfter.Should().NotBeNull();
        new[] { !firstAfter!.IsDisabled, !secondAfter!.IsDisabled }
            .Count(enabled => enabled)
            .Should().Be(1, "one enabled administrator always remains");

        (await users.IsInRoleAsync(firstAfter, IdentityAuthService.SystemAdminRole)).Should().BeTrue();
        (await users.IsInRoleAsync(secondAfter, IdentityAuthService.SystemAdminRole)).Should().BeTrue();
    }

    /// <summary>Runs one service call as the given acting user on its own scope; null when it was allowed.</summary>
    private static async Task<Exception?> AttemptAsync(
        IServiceProvider provider, string actingUserId, Func<IdentityAuthService, Task> call)
    {
        await using var scope = provider.CreateAsyncScope();
        using var acting = AmbientCurrentUser.ActAs(actingUserId);
        var service = scope.ServiceProvider.GetRequiredService<IdentityAuthService>();
        try
        {
            await call(service);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static async Task<string> CreateAdministratorAsync(IServiceProvider provider, string prefix)
    {
        await using var scope = provider.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        if (!await roles.RoleExistsAsync(IdentityAuthService.SystemAdminRole))
            await roles.CreateAsync(new IdentityRole(IdentityAuthService.SystemAdminRole));

        var userId = await CreateUserAsync(provider, prefix);
        var user = await users.FindByIdAsync(userId);
        user.Should().NotBeNull();
        var granted = await users.AddToRoleAsync(user!, IdentityAuthService.SystemAdminRole);
        granted.Succeeded.Should().BeTrue(string.Join("; ", granted.Errors.Select(error => error.Description)));
        return userId;
    }

    private static async Task<string> CreateUserAsync(IServiceProvider provider, string prefix)
    {
        await using var scope = provider.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        var username = $"{prefix}-{Guid.NewGuid():N}";
        var user = new AppUser
        {
            UserName = username,
            Email = $"{username}@example.test",
            EmailConfirmed = true,
        };
        var created = await users.CreateAsync(user, Password);
        created.Succeeded.Should().BeTrue(string.Join("; ", created.Errors.Select(error => error.Description)));
        return user.Id;
    }

    private static async Task DemoteOtherAdministratorsAsync(IServiceProvider provider, params string[] keep)
    {
        await using var scope = provider.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        foreach (var administrator in await users.GetUsersInRoleAsync(IdentityAuthService.SystemAdminRole))
        {
            if (keep.Contains(administrator.Id)) continue;
            (await users.RemoveFromRoleAsync(administrator, IdentityAuthService.SystemAdminRole)).Succeeded.Should().BeTrue();
        }
    }

    private static ServiceProvider BuildProvider(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:Issuer"] = "auditnode-tests",
                ["Identity:Audience"] = "auditnode-tests",
                ["Identity:SigningKey"] = SigningKey,
            })
            .Build());
        services.AddDbContext<AuditDbContext>(options => options.UseNpgsql(connectionString));
        services.AddIdentityCore<AppUser>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AuditDbContext>();
        services.AddSingleton<SignInThrottle>();
        services.AddScoped<ISystemAdminMutationLock, PostgresSystemAdminMutationLock>();
        services.AddScoped<IIdentityTokenIssuer, IdentityTokenIssuer>();
        services.AddScoped<IRefreshTokenStore, RefreshTokenStore>();
        services.AddScoped<ICurrentUserService, AmbientCurrentUser>();
        services.AddScoped<IdentityAuthService>();
        return services.BuildServiceProvider();
    }

    /// <summary>The acting user a test names, carried on the execution context of the call that needs it.</summary>
    private sealed class AmbientCurrentUser : ICurrentUserService
    {
        private static readonly AsyncLocal<string?> Acting = new();

        public string? UserId => Acting.Value;

        public static IDisposable ActAs(string? userId)
        {
            var previous = Acting.Value;
            Acting.Value = userId;
            return new Reset(previous);
        }

        private sealed class Reset(string? previous) : IDisposable
        {
            public void Dispose() => Acting.Value = previous;
        }
    }
}
