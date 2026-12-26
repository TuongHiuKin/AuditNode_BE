using System.Globalization;
using System.Security.Claims;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Identity;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AuditNode.API.IntegrationTests.Admin;

/// <summary>
/// The last enabled administrator is refused before any entry is written for the refused change.
/// The call runs through the real identity service on a database of its own, because the refusal
/// only happens while the target is the only enabled administrator in the store.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class AdminAuditLogLastAdministratorTests
{
    [Fact]
    public async Task A_refused_change_to_the_last_administrator_records_no_entry()
    {
        await using var database = await TemporaryDatabase.CreateAsync();
        await database.MigrateAsync();
        using var factory = new RealIdentityOn(database.ConnectionString);

        var target = await CreateAccountAsync(factory, "audit-last-admin", systemAdmin: true);
        var actor = await CreateAccountAsync(factory, "audit-last-admin-actor");

        foreach (var call in new Func<IdentityAuthService, Task>[]
        {
            service => service.SetEnabledAsync(target.Id, enabled: false),
            service => service.SetSystemAdminAsync(target.Id, enabled: false),
            service => service.DeleteUserAsync(target.Id),
        })
        {
            var outcome = await AttemptAsAsync(factory, actor.Id, call);
            outcome.Should().BeOfType<IdentityConflictException>(
                "the change would leave no enabled administrator");
        }

        (await CountEntriesAsync(database.ConnectionString)).Should().Be(0,
            "a refused change writes no audit entry");

        var survivor = await AdminUserTestData.ReadAsync(factory.Services, target.Id);
        survivor.Should().NotBeNull();
        survivor!.Enabled.Should().BeTrue();
        survivor.IsSystemAdmin.Should().BeTrue();
    }

    private static async Task<Exception?> AttemptAsAsync(
        RealIdentityOn factory, string actorUserId, Func<IdentityAuthService, Task> call)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, actorUserId)], "Test")),
        };
        try
        {
            var service = scope.ServiceProvider.GetRequiredService<IdentityAuthService>();
            await call(service);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static async Task<TestAccount> CreateAccountAsync(
        RealIdentityOn factory, string prefix, bool systemAdmin = false)
    {
        var username = AdminUserTestData.Unique(prefix);
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        if (systemAdmin && !await roles.RoleExistsAsync(AdminUserTestData.SystemAdminRole))
            await roles.CreateAsync(new IdentityRole(AdminUserTestData.SystemAdminRole));

        var user = new AppUser
        {
            Id = Guid.NewGuid().ToString(),
            UserName = username,
            Email = $"{username}@example.test",
            EmailConfirmed = true,
        };
        var created = await users.CreateAsync(user, AdminUserTestData.Password);
        created.Succeeded.Should().BeTrue(string.Join("; ", created.Errors.Select(error => error.Description)));
        if (systemAdmin)
        {
            var granted = await users.AddToRoleAsync(user, AdminUserTestData.SystemAdminRole);
            granted.Succeeded.Should().BeTrue(string.Join("; ", granted.Errors.Select(error => error.Description)));
        }
        return new TestAccount(user.Id, username, user.Email);
    }

    private static async Task<long> CountEntriesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM admin_audit_entries";
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The API host with the real identity service behind the admin interfaces, pointed at the
    /// disposable database this test created for itself.
    /// </summary>
    private sealed class RealIdentityOn(string connectionString) : AuditNodeWebApplicationFactory(connectionString)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("RateLimiting:AuthPermitLimit", "500");
            builder.ConfigureServices(services =>
            {
                services.AddScoped<IIdentityAuthService>(provider => provider.GetRequiredService<IdentityAuthService>());
                services.AddScoped<IIdentityAdminService>(provider => provider.GetRequiredService<IdentityAuthService>());
            });
        }
    }

    /// <summary>An empty database, created and dropped by the test that uses it.</summary>
    private sealed class TemporaryDatabase : IAsyncDisposable
    {
        private readonly string _adminConnectionString;

        private TemporaryDatabase(string name, string connectionString, string adminConnectionString)
        {
            Name = name;
            ConnectionString = connectionString;
            _adminConnectionString = adminConnectionString;
        }

        private string Name { get; }
        public string ConnectionString { get; }

        public static async Task<TemporaryDatabase> CreateAsync()
        {
            var baseConnectionString = TestDatabase.RequireConnectionString();
            var name = $"auditnode_auditlog_test_{Guid.NewGuid():N}";
            var admin = new NpgsqlConnectionStringBuilder(baseConnectionString) { Database = "postgres" };
            var target = new NpgsqlConnectionStringBuilder(baseConnectionString) { Database = name };

            await using var connection = new NpgsqlConnection(admin.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE {new NpgsqlCommandBuilder().QuoteIdentifier(name)}";
            await command.ExecuteNonQueryAsync();

            return new TemporaryDatabase(name, target.ConnectionString, admin.ConnectionString);
        }

        public async Task MigrateAsync()
        {
            await TestDatabase.MigrateAsync(ConnectionString);
        }

        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            await using var connection = new NpgsqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"DROP DATABASE {new NpgsqlCommandBuilder().QuoteIdentifier(Name)} WITH (FORCE)";
            await command.ExecuteNonQueryAsync();
        }
    }
}
