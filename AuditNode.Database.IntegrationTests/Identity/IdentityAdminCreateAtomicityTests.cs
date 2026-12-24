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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuditNode.Database.IntegrationTests.Identity;

/// <summary>
/// Creating an administrator writes the account and its role together: both live in one database
/// transaction against the real store, so a grant that does not succeed rolls the account back,
/// a fresh read finds nothing and the name is free to be created again. The grant is refused by
/// a UserManager double on top of the real store; the compensating delete it replaces is refused
/// as well, because it would run on the context that still tracks the failed role write.
/// </summary>
[Trait("Category", "PostgreSQL")]
[Trait("Suite", "IdentityAdminCreate")]
[Collection(PostgreSqlCollection.Name)]
public sealed class IdentityAdminCreateAtomicityTests
{
    private const string Password = "Sup3rSecret!pass";
    private const string SigningKey = "be153-create-atomicity-test-signing-key";

    [Fact]
    public async Task A_role_grant_that_throws_leaves_no_account_and_the_name_can_be_created_again()
    {
        var username = $"atomic-throws-{Guid.NewGuid():N}";
        await AssertRefusedGrantLeavesNothingBehindAsync(username, RoleGrantFailure.Throws);
    }

    [Fact]
    public async Task A_role_grant_refused_with_a_failed_result_leaves_no_account_and_the_name_can_be_created_again()
    {
        var username = $"atomic-refused-{Guid.NewGuid():N}";
        await AssertRefusedGrantLeavesNothingBehindAsync(username, RoleGrantFailure.FailedResult);
    }

    private static async Task AssertRefusedGrantLeavesNothingBehindAsync(string username, RoleGrantFailure failure)
    {
        var email = $"{username}@example.test";
        await using var database = await PostgreSqlTestEnvironment.CreateMigrationDatabaseAsync();
        await PostgreSqlTestEnvironment.MigrateDatabaseAsync(database.ConnectionString);

        await using var refusing = BuildProvider(database.ConnectionString, failure);

        Exception? outcome = null;
        await using (var attempt = refusing.CreateAsyncScope())
        {
            var service = attempt.ServiceProvider.GetRequiredService<IdentityAuthService>();
            try
            {
                await service.CreateUserAsync(
                    new CreateIdentityAdminUserDto(username, email, Password, SystemAdmin: true));
            }
            catch (Exception exception)
            {
                outcome = exception;
            }
        }

        outcome.Should().BeOfType<IdentityInvariantViolationException>(
            "a role grant that does not succeed must fail the create request");

        await using var provider = BuildProvider(database.ConnectionString);
        await using (var fresh = provider.CreateAsyncScope())
        {
            var users = fresh.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            (await users.FindByNameAsync(username)).Should().BeNull(
                "account and role share one transaction, so the account does not outlive a grant it never received");
            (await users.FindByEmailAsync(email)).Should().BeNull(
                "the rolled-back create must not keep the email address either");
        }

        string createdId;
        await using (var retry = provider.CreateAsyncScope())
        {
            var service = retry.ServiceProvider.GetRequiredService<IdentityAuthService>();
            createdId = await service.CreateUserAsync(
                new CreateIdentityAdminUserDto(username, email, Password, SystemAdmin: true));
        }

        createdId.Should().NotBeNullOrWhiteSpace();
        await using (var verify = provider.CreateAsyncScope())
        {
            var users = verify.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var created = await users.FindByNameAsync(username);
            created.Should().NotBeNull("the rollback released the name for the same account");
            created!.Id.Should().Be(createdId);
            (await users.IsInRoleAsync(created, IdentityAuthService.SystemAdminRole))
                .Should().BeTrue("the retried create stores the account and the role together");
        }
    }

    private static ServiceProvider BuildProvider(string connectionString, RoleGrantFailure? failure = null)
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

        if (failure is { } mode)
        {
            // Registered after the identity stores so this UserManager, on the same real store and
            // DbContext, decides what the role grant answers.
            services.AddScoped<UserManager<AppUser>>(provider => new RefusingRoleGrantUserManager(
                provider.GetRequiredService<IUserStore<AppUser>>(),
                provider.GetRequiredService<IOptions<IdentityOptions>>(),
                provider.GetRequiredService<IPasswordHasher<AppUser>>(),
                provider.GetRequiredService<IEnumerable<IUserValidator<AppUser>>>(),
                provider.GetRequiredService<IEnumerable<IPasswordValidator<AppUser>>>(),
                provider.GetRequiredService<ILookupNormalizer>(),
                provider.GetRequiredService<IdentityErrorDescriber>(),
                provider,
                provider.GetRequiredService<ILogger<UserManager<AppUser>>>(),
                mode));
        }

        services.AddSingleton<SignInThrottle>();
        services.AddScoped<ISystemAdminMutationLock, PostgresSystemAdminMutationLock>();
        services.AddScoped<IIdentityTokenIssuer, IdentityTokenIssuer>();
        services.AddScoped<IRefreshTokenStore, RefreshTokenStore>();
        services.AddScoped<ICurrentUserService, NoActingUser>();
        services.AddScoped<IdentityAuthService>();
        return services.BuildServiceProvider();
    }

    private enum RoleGrantFailure
    {
        Throws,
        FailedResult,
    }

    /// <summary>
    /// A UserManager over the real store whose role grant never succeeds. The delete is refused
    /// too: in the write order this replaces, the compensating delete runs on the DbContext that
    /// still tracks the failed role write.
    /// </summary>
    private sealed class RefusingRoleGrantUserManager(
        IUserStore<AppUser> store,
        IOptions<IdentityOptions> optionsAccessor,
        IPasswordHasher<AppUser> passwordHasher,
        IEnumerable<IUserValidator<AppUser>> userValidators,
        IEnumerable<IPasswordValidator<AppUser>> passwordValidators,
        ILookupNormalizer keyNormalizer,
        IdentityErrorDescriber errors,
        IServiceProvider services,
        ILogger<UserManager<AppUser>> logger,
        RoleGrantFailure failure)
        : UserManager<AppUser>(
            store, optionsAccessor, passwordHasher, userValidators, passwordValidators,
            keyNormalizer, errors, services, logger)
    {
        public override Task<IdentityResult> AddToRoleAsync(AppUser user, string role) =>
            failure == RoleGrantFailure.Throws
                ? throw new InvalidOperationException("The role grant failed.")
                : Task.FromResult(IdentityResult.Failed(new IdentityError
                {
                    Code = "RoleGrantRefused",
                    Description = "The role grant was refused.",
                }));

        public override Task<IdentityResult> DeleteAsync(AppUser user) =>
            throw new DbUpdateException("The account delete was refused.");
    }

    private sealed class NoActingUser : ICurrentUserService
    {
        public string? UserId => null;
    }
}
