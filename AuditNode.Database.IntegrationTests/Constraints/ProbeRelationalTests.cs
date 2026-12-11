using AuditNode.Domain.Entities;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using AppEntity = AuditNode.Domain.Entities.Application;

namespace AuditNode.Database.IntegrationTests.Constraints;

/// <summary>
/// The probe tables are written by a background service and read by the status API, so the
/// invariants that keep them honest are enforced by PostgreSQL: one latest row per port
/// mapping, a closed status set, a relative HTTP path and no rows left behind when a port
/// mapping is deleted.
/// </summary>
[Trait("Category", "PostgreSQL")]
[Trait("Suite", "Relational")]
[Collection(PostgreSqlCollection.Name)]
public sealed class ProbeRelationalTests(PostgreSqlDatabaseFixture database)
{
    [Fact]
    public async Task Deleting_a_port_mapping_removes_its_probe_state()
    {
        var seed = await SeedPortAsync(database.ConnectionString);

        await using (var context = PostgreSqlTestEnvironment.CreateContext(database.ConnectionString))
        {
            var port = await context.PortMappings.SingleAsync(item => item.Id == seed.Port.Id);
            context.PortMappings.Remove(port);
            await context.SaveChangesAsync();
        }

        await using var verification = PostgreSqlTestEnvironment.CreateContext(database.ConnectionString);
        (await verification.ProbeResults.AnyAsync(item => item.PortMappingId == seed.Port.Id)).Should().BeFalse();
        (await verification.ProbeStatusChanges.AnyAsync(item => item.PortMappingId == seed.Port.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task A_port_mapping_keeps_one_latest_result()
    {
        var seed = await SeedPortAsync(database.ConnectionString);

        await using var context = PostgreSqlTestEnvironment.CreateContext(database.ConnectionString);
        context.ProbeResults.Add(Result(seed.Port.Id, "UP"));
        var action = () => context.SaveChangesAsync();

        var exception = await action.Should().ThrowAsync<DbUpdateException>();
        exception.Which.InnerException.Should().BeOfType<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task A_status_outside_the_model_set_is_rejected()
    {
        var seed = await SeedPortAsync(database.ConnectionString);

        await using var context = PostgreSqlTestEnvironment.CreateContext(database.ConnectionString);
        context.ProbeStatusChanges.Add(new ProbeStatusChange
        {
            Id = Guid.NewGuid(), PortMappingId = seed.Port.Id,
            OldStatus = "UP", NewStatus = "MAYBE", At = DateTime.UtcNow,
        });
        var action = () => context.SaveChangesAsync();

        var exception = await action.Should().ThrowAsync<DbUpdateException>();
        exception.Which.InnerException.Should().BeOfType<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task An_http_probe_path_must_start_with_a_slash()
    {
        var seed = await SeedPortAsync(database.ConnectionString);

        await using var context = PostgreSqlTestEnvironment.CreateContext(database.ConnectionString);
        var port = await context.PortMappings.SingleAsync(item => item.Id == seed.Port.Id);
        port.ProbeHttpPath = "health";
        var action = () => context.SaveChangesAsync();

        var exception = await action.Should().ThrowAsync<DbUpdateException>();
        exception.Which.InnerException.Should().BeOfType<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task History_is_indexed_by_port_mapping_and_time()
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT indexdef FROM pg_indexes WHERE tablename = 'probe_status_changes'";
        await using var reader = await command.ExecuteReaderAsync();

        var definitions = new List<string>();
        while (await reader.ReadAsync())
            definitions.Add(reader.GetString(0));

        definitions.Should().Contain(definition =>
            definition.Contains("port_mapping_id", StringComparison.Ordinal) &&
            definition.Contains(" at", StringComparison.Ordinal));
    }

    private async Task<(string Owner, PortMapping Port)> SeedPortAsync(string connectionString)
    {
        var owner = $"probe-owner-{Guid.NewGuid():N}";
        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Name = "Probe relational", Location = "Test",
        };
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, DatacenterId = datacenter.Id,
            Hostname = "probe-relational", IpAddress = "10.243.1.1", OsType = "Linux",
            Environment = "Test", Status = "Up",
        };
        var application = new AppEntity
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, AppCode = "PROBE-APP", AppName = "Probe app",
            OwnerTeam = "Test", Risk = "Low", Icon = string.Empty, TechStack = string.Empty,
        };
        var port = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, ServerId = server.Id, AppId = application.Id,
            PortNumber = 65301, Protocol = "TCP", ProbeEnabled = true,
            ProbeKind = "HTTP", ProbeHttpPath = "/health",
        };
        var result = Result(port.Id, "UNKNOWN");
        var change = new ProbeStatusChange
        {
            Id = Guid.NewGuid(), PortMappingId = port.Id,
            OldStatus = "UNKNOWN", NewStatus = "UP", At = DateTime.UtcNow,
        };

        await using var context = PostgreSqlTestEnvironment.CreateContext(connectionString);
        context.AddRange(datacenter, server, application, port, result, change);
        await context.SaveChangesAsync();
        return (owner, port);
    }

    private static ProbeResult Result(Guid portMappingId, string status) => new()
    {
        Id = Guid.NewGuid(), PortMappingId = portMappingId, Status = status,
        LatencyMs = 12, CheckedAt = DateTime.UtcNow, ChangedAt = DateTime.UtcNow,
    };
}
