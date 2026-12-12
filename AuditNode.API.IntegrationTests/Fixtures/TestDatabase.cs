using AuditNode.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AuditNode.API.IntegrationTests.Fixtures;

internal static class TestDatabase
{
    public const string EnvironmentVariable = "AUDITNODE_TEST_POSTGRES";

    public static string RequireConnectionString() =>
        Environment.GetEnvironmentVariable(EnvironmentVariable)
        ?? throw new InvalidOperationException(
            $"Set {EnvironmentVariable} to a disposable PostgreSQL database before running API integration tests.");

    /// <summary>
    /// Migrates before a host is built: the API refuses to start on a schema that is behind the
    /// code, so a fixture that migrated after starting would never get as far as its first test.
    /// </summary>
    public static async Task MigrateAsync(string connectionString)
    {
        var options = new DbContextOptionsBuilder<AuditDbContext>().UseNpgsql(connectionString).Options;
        await using var database = new AuditDbContext(options);
        await database.Database.MigrateAsync();
    }
}
