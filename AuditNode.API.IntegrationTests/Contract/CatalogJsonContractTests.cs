using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Contract;

/// <summary>
/// Pins the JSON a frontend build reads: property names, JSON value kinds and the explicit nulls
/// a client relies on. These tests read the response text, so a property that is renamed,
/// removed or retyped fails them even though the C# type still compiles. Extra fields are
/// allowed - a field may be added without breaking a released client.
/// </summary>
[Trait("Category", "ApiIntegration")]
[Trait("Category", "Contract")]
public sealed class CatalogJsonContractTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    [Fact]
    public async Task Probe_status_row_keeps_the_property_names_and_json_types_the_frontend_reads()
    {
        var owner = NewUser();
        var checkedAt = new DateTime(2026, 12, 1, 8, 30, 0, DateTimeKind.Utc);
        var seeded = await SeedMappingAsync(owner, ProbeKinds.Tcp, ProbeStatuses.Up, latencyMs: 12, checkedAt);

        using var client = await AuthorizedAsync(owner);
        var response = await client.GetAsync("/api/v1/probe-status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        document.RootElement.ValueKind.Should().Be(JsonValueKind.Array, "the status list is a bare array");

        var row = Row(document.RootElement, "portMappingId", seeded.PortMappingId);

        Field(row, "portMappingId", JsonValueKind.String).GetString()
            .Should().Be(seeded.PortMappingId.ToString());
        Field(row, "serverId", JsonValueKind.String).GetString()
            .Should().Be(seeded.ServerId.ToString());
        Field(row, "serverHostname", JsonValueKind.String).GetString().Should().Be(seeded.Hostname);
        Field(row, "serverIpAddress", JsonValueKind.String).GetString().Should().Be("10.20.30.40");
        Field(row, "applicationId", JsonValueKind.String).GetString()
            .Should().Be(seeded.ApplicationId.ToString());
        Field(row, "appCode", JsonValueKind.String).GetString().Should().Be(seeded.AppCode);
        Field(row, "appName", JsonValueKind.String).GetString().Should().Be("Contract app");
        Field(row, "portNumber", JsonValueKind.Number).GetInt32().Should().Be(8080);
        Field(row, "protocol", JsonValueKind.String).GetString().Should().Be("TCP");
        Field(row, "probeEnabled", JsonValueKind.False);
        Field(row, "probeKind", JsonValueKind.String).GetString().Should().Be(ProbeKinds.Tcp);
        Field(row, "probeHttpPath", JsonValueKind.Null);
        Field(row, "status", JsonValueKind.String).GetString().Should().Be(ProbeStatuses.Up);
        Field(row, "latencyMs", JsonValueKind.Number).GetInt32().Should().Be(12);
        Field(row, "canEdit", JsonValueKind.True);

        var checkedAtText = Field(row, "checkedAt", JsonValueKind.String).GetString();
        DateTimeOffset.TryParse(
                checkedAtText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedCheckedAt)
            .Should().BeTrue($"'{checkedAtText}' must stay a parseable timestamp");
        checkedAtText.Should().EndWith("Z", "the frontend reads every timestamp as UTC");
        parsedCheckedAt.UtcDateTime.Should().Be(checkedAt);

        var changedAtText = Field(row, "changedAt", JsonValueKind.String).GetString();
        DateTimeOffset.TryParse(
                changedAtText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _)
            .Should().BeTrue($"'{changedAtText}' must stay a parseable timestamp");
        changedAtText.Should().EndWith("Z", "the frontend reads every timestamp as UTC");
    }

    [Fact]
    public async Task Probe_status_row_writes_absent_values_as_explicit_nulls()
    {
        var owner = NewUser();
        var seeded = await SeedMappingAsync(owner, ProbeKinds.Http, status: null, httpPath: "/health");

        using var client = await AuthorizedAsync(owner);
        var body = await GetOkAsync(client, "/api/v1/probe-status");
        using var document = JsonDocument.Parse(body);

        var row = Row(document.RootElement, "portMappingId", seeded.PortMappingId);

        Field(row, "status", JsonValueKind.String).GetString().Should().Be(ProbeStatuses.Unknown,
            "a port that has never been probed still carries a status");
        Field(row, "probeKind", JsonValueKind.String).GetString().Should().Be(ProbeKinds.Http);
        Field(row, "probeHttpPath", JsonValueKind.String).GetString().Should().Be("/health");

        // Present and null, not omitted: a client that reads probe-status?.latencyMs expects the key.
        Field(row, "latencyMs", JsonValueKind.Null);
        Field(row, "checkedAt", JsonValueKind.Null);
        Field(row, "changedAt", JsonValueKind.Null);
    }

    [Fact]
    public async Task Servers_page_envelope_and_row_keep_the_property_names_and_json_types_the_frontend_reads()
    {
        var owner = NewUser();
        var seeded = await SeedMappingAsync(owner, ProbeKinds.Tcp, ProbeStatuses.Up);

        using var client = await AuthorizedAsync(owner);
        var body = await GetOkAsync(client, "/api/v1/servers");
        using var document = JsonDocument.Parse(body);

        var page = document.RootElement;
        page.ValueKind.Should().Be(JsonValueKind.Object);
        var items = Field(page, "items", JsonValueKind.Array).EnumerateArray().ToArray();
        Field(page, "nextCursor", JsonValueKind.Null);
        Field(page, "hasNextPage", JsonValueKind.False);

        var row = items.Should().ContainSingle(
                item => item.GetProperty("id").GetString() == seeded.ServerId.ToString())
            .Subject;

        Field(row, "id", JsonValueKind.String).GetString().Should().Be(seeded.ServerId.ToString());
        Field(row, "datacenterId", JsonValueKind.String).GetString()
            .Should().Be(seeded.DatacenterId.ToString());
        Field(row, "ipAddress", JsonValueKind.String).GetString().Should().Be("10.20.30.40");
        Field(row, "hostname", JsonValueKind.String).GetString().Should().Be(seeded.Hostname);
        Field(row, "osType", JsonValueKind.String).GetString().Should().Be("Linux");
        Field(row, "environment", JsonValueKind.String).GetString().Should().Be("Test");
        Field(row, "datacenter", JsonValueKind.String).GetString().Should().Be(seeded.DatacenterName);
        Field(row, "status", JsonValueKind.String).GetString().Should().Be("Active");
        Field(row, "ownerUserId", JsonValueKind.String).GetString().Should().Be(owner);
        Field(row, "effectivePermission", JsonValueKind.String).GetString().Should().Be("owner");
        Field(row, "sharedLabelIds", JsonValueKind.Array);
        Field(row, "labels", JsonValueKind.Array);

        var capabilities = Field(row, "capabilities", JsonValueKind.Object);
        foreach (var name in new[]
                 {
                     "canRead", "canEditProperties", "canCreate", "canDelete", "canChangeLabels",
                     "canManageGrants"
                 })
        {
            Field(capabilities, name, JsonValueKind.True);
        }

        Field(capabilities, "canChangeOwner", JsonValueKind.False);

        var applications = Field(row, "applications", JsonValueKind.Array).EnumerateArray().ToArray();
        applications.Should().ContainSingle(
            application => application.GetProperty("portMappingId").GetString()
                == seeded.PortMappingId.ToString());
        var onServer = applications.Single(
            application => application.GetProperty("portMappingId").GetString()
                == seeded.PortMappingId.ToString());

        Field(onServer, "portMappingId", JsonValueKind.String).GetString()
            .Should().Be(seeded.PortMappingId.ToString());
        Field(onServer, "id", JsonValueKind.String).GetString().Should().Be(seeded.ApplicationId.ToString());
        Field(onServer, "appCode", JsonValueKind.String).GetString().Should().Be(seeded.AppCode);
        Field(onServer, "appName", JsonValueKind.String).GetString().Should().Be("Contract app");
        Field(onServer, "ownerTeam", JsonValueKind.String).GetString().Should().Be("core");
        Field(onServer, "portNumber", JsonValueKind.Number).GetInt32().Should().Be(8080);
        Field(onServer, "protocol", JsonValueKind.String).GetString().Should().Be("TCP");
    }

    /// <summary>
    /// Reads one field and pins both its presence and its JSON kind. A property that is renamed
    /// keeps the C# type compiling while every client that reads the old name sees nothing, so
    /// absence is the failure this test class exists for.
    /// </summary>
    private static JsonElement Field(JsonElement element, string name, JsonValueKind kind)
    {
        element.TryGetProperty(name, out var value)
            .Should().BeTrue($"the response must keep the field '{name}'; renaming or dropping it breaks a client");
        value.ValueKind.Should().Be(kind, $"'{name}' must stay a JSON {kind}");
        return value;
    }

    private static JsonElement Row(JsonElement list, string idField, Guid id)
    {
        var rows = list.EnumerateArray()
            .Where(row => row.TryGetProperty(idField, out var value) && value.GetString() == id.ToString())
            .ToArray();
        rows.Should().ContainSingle($"the list must carry exactly one row for '{idField}' {id}");
        return rows[0];
    }

    private static async Task<string> GetOkAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    private static string NewUser() => $"contract-user-{Guid.NewGuid():N}";

    private async Task<HttpClient> AuthorizedAsync(string userId)
    {
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.CreateTokenAsync(userId));
        return client;
    }

    private async Task<SeededCatalog> SeedMappingAsync(
        string ownerUserId, string probeKind, string? status, int? latencyMs = null,
        DateTime? checkedAt = null, string? httpPath = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, Name = $"Contract DC {Guid.NewGuid():N}",
            Location = "Test"
        };
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, DatacenterId = datacenter.Id,
            IpAddress = "10.20.30.40", Hostname = $"contract-host-{Guid.NewGuid():N}", OsType = "Linux",
            Environment = "Test", Status = "Active"
        };
        var application = new AuditNode.Domain.Entities.Application
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, AppCode = $"CT{Guid.NewGuid():N}"[..12],
            AppName = "Contract app", OwnerTeam = "core", Risk = "LOW", TechStack = "dotnet"
        };
        var mapping = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, ServerId = server.Id, AppId = application.Id,
            PortNumber = 8080, Protocol = "TCP", ProbeEnabled = false, ProbeKind = probeKind,
            ProbeHttpPath = httpPath
        };

        database.AddRange(datacenter, server, application, mapping);

        if (status is not null)
        {
            database.ProbeResults.Add(new ProbeResult
            {
                Id = Guid.NewGuid(), PortMappingId = mapping.Id, Status = status, LatencyMs = latencyMs,
                CheckedAt = checkedAt ?? DateTime.UtcNow, ChangedAt = checkedAt ?? DateTime.UtcNow
            });
        }

        await database.SaveChangesAsync();
        return new SeededCatalog(
            datacenter.Id, datacenter.Name, server.Id, server.Hostname, application.Id,
            application.AppCode, mapping.Id);
    }

    private sealed record SeededCatalog(
        Guid DatacenterId, string DatacenterName, Guid ServerId, string Hostname,
        Guid ApplicationId, string AppCode, Guid PortMappingId);
}
