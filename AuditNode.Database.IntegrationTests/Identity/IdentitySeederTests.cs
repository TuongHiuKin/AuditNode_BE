using AuditNode.Application.DTOs;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Identity;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AuditNode.Database.IntegrationTests.Identity;

/// <summary>
/// The bootstrap administrator is a first-run convenience that must never become an escalation
/// path. Each test states one rule: nothing to do once an admin exists, refuse rather than
/// promote a squatted username, create exactly once under a concurrent start, and roll back
/// completely when the account cannot be created.
/// </summary>
[Trait("Category", "PostgreSQL")]
[Trait("Suite", "IdentitySeeder")]
[Collection(PostgreSqlCollection.Name)]
public sealed class IdentitySeederTests
{
    private const string Username = "bootstrap-admin";
    private const string Email = "bootstrap@auditnode.test";
    private const string Password = "Bootstrap!Pass1";

    [Fact]
    public async Task Empty_database_gets_exactly_one_bootstrap_administrator()
    {
        await using var database = await PostgreSqlTestEnvironment.CreateMigrationDatabaseAsync();
        await using var provider = BuildProvider(database.ConnectionString);
        await MigrateAsync(provider);

        await SeedAsync(provider, Username);

        var users = provider.GetRequiredService<UserManager<AppUser>>();
        var created = await users.FindByNameAsync(Username);
        created.Should().NotBeNull();
        (await users.IsInRoleAsync(created!, IdentityAuthService.SystemAdminRole)).Should().BeTrue();
    }

    [Fact]
    public async Task An_existing_administrator_makes_the_seeder_a_no_op()
    {
        await using var database = await PostgreSqlTestEnvironment.CreateMigrationDatabaseAsync();
        await using var provider = BuildProvider(database.ConnectionString);
        await MigrateAsync(provider);

        // A second configured name must not be created once somebody already administers the system.
        await SeedAsync(provider, "first-admin");
        await SeedAsync(provider, Username);

        var users = provider.GetRequiredService<UserManager<AppUser>>();
        (await users.FindByNameAsync(Username)).Should().BeNull(
            "the bootstrap identity is only for a database that has no administrator");
    }

    [Fact]
    public async Task A_squatted_username_is_refused_instead_of_being_promoted()
    {
        await using var database = await PostgreSqlTestEnvironment.CreateMigrationDatabaseAsync();
        await using var provider = BuildProvider(database.ConnectionString);
        await MigrateAsync(provider);

        // Somebody registered the configured name before the first administrator existed.
        var users = provider.GetRequiredService<UserManager<AppUser>>();
        var squatter = new AppUser { UserName = Username, Email = Email, EmailConfirmed = true };
        (await users.CreateAsync(squatter, "Squatter!Pass1")).Succeeded.Should().BeTrue();

        var seed = () => SeedAsync(provider, Username);

        await seed.Should().ThrowAsync<IdentityConfigurationException>()
            .WithMessage("*already taken*");

        var reloaded = await users.FindByNameAsync(Username);
        (await users.IsInRoleAsync(reloaded!, IdentityAuthService.SystemAdminRole)).Should().BeFalse(
            "promoting whoever claimed the name would hand out administrative rights");
    }

    [Fact]
    public async Task Two_concurrent_starts_create_one_administrator_and_both_succeed()
    {
        await using var database = await PostgreSqlTestEnvironment.CreateMigrationDatabaseAsync();
        await using var providerA = BuildProvider(database.ConnectionString);
        await using var providerB = BuildProvider(database.ConnectionString);
        // One migration for the shared database; two providers model two processes.
        await MigrateAsync(providerA);

        // Both processes see an empty database and race. The transaction-scoped advisory lock
        // serialises them, so the second finds an administrator and returns without error.
        await Task.WhenAll(SeedAsync(providerA, Username), SeedAsync(providerB, Username));

        var users = providerA.GetRequiredService<UserManager<AppUser>>();
        var admins = await users.GetUsersInRoleAsync(IdentityAuthService.SystemAdminRole);
        admins.Should().ContainSingle();
    }

    [Fact]
    public async Task A_password_the_policy_rejects_leaves_no_partial_account()
    {
        await using var database = await PostgreSqlTestEnvironment.CreateMigrationDatabaseAsync();
        await using var provider = BuildProvider(database.ConnectionString);
        await MigrateAsync(provider);

        var seed = () => SeedAsync(provider, Username, password: "short");

        await seed.Should().ThrowAsync<IdentityConfigurationException>();

        var users = provider.GetRequiredService<UserManager<AppUser>>();
        (await users.FindByNameAsync(Username)).Should().BeNull(
            "a rejected bootstrap must not leave a half-created account behind");
    }

    /// <summary>
    /// Migrates once per database. Calling MigrateAsync twice is not harmless here: the catalog
    /// migrations refuse to adopt an untracked schema, so a second run on a populated database
    /// aborts with a preflight error rather than a no-op.
    /// </summary>
    private static Task MigrateAsync(IServiceProvider provider) =>
        provider.GetRequiredService<AuditDbContext>().Database.MigrateAsync();

    private static async Task SeedAsync(IServiceProvider provider, string username, string password = Password)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [IdentitySeeder.UsernameKey] = username,
                [IdentitySeeder.EmailKey] = Email,
                [IdentitySeeder.PasswordKey] = password,
            })
            .Build();

        await IdentitySeeder.SeedAsync(
            provider, configuration, NullLogger.Instance, CancellationToken.None);
    }

    private static ServiceProvider BuildProvider(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AuditDbContext>(options => options.UseNpgsql(connectionString));
        services.AddIdentityCore<AppUser>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AuditDbContext>();
        // AddDefaultTokenProviders lives in the ASP.NET Core Identity assembly, which this
        // project does not reference; the seeder never issues tokens, so it is not needed here.
        return services.BuildServiceProvider();
    }
}
