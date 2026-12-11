using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AuditNode.API.IntegrationTests.Startup;

/// <summary>
/// Migrations stay a manual deploy step, so the API has to refuse a schema it was not built
/// for. Starting anyway serves requests against columns that do not exist yet.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class PendingMigrationsTests
{
    [Fact]
    public async Task Pending_migration_refuses_startup()
    {
        await using var database = await TemporaryDatabase.CreateAsync();

        using var factory = new AuditNodeWebApplicationFactory(database.ConnectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Task.FromResult(factory.CreateClient()));

        exception.Message.Should().Contain("--migrate-only")
            .And.Contain("pending");
    }

    [Fact]
    public async Task Up_to_date_schema_starts()
    {
        await using var database = await TemporaryDatabase.CreateAsync();
        await database.MigrateAsync();

        using var factory = new AuditNodeWebApplicationFactory(database.ConnectionString);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready");

        response.IsSuccessStatusCode.Should().BeTrue();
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
            var name = $"auditnode_startup_test_{Guid.NewGuid():N}";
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
            var options = new DbContextOptionsBuilder<AuditDbContext>().UseNpgsql(ConnectionString).Options;
            await using var context = new AuditDbContext(options);
            await context.Database.MigrateAsync();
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
