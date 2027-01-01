using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using FluentAssertions;
using static AuditNode.API.IntegrationTests.Inventory.ProjectScanImportTestData;

namespace AuditNode.API.IntegrationTests.Inventory;

/// <summary>
/// The naming points from the trial run: a new application takes the service name as written in
/// the scan as its <c>appName</c>, an existing application keeps its stored name, and a port
/// conflict names the caller's own application that holds the port by its code. Every case seeds
/// its own owner.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ProjectScanNamingTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    // ---------------- 1. appName of a new application ----------------

    [Fact]
    public async Task A_new_application_takes_the_service_name_as_written_in_the_scan_as_its_name()
    {
        var owner = NewUser("scan-appname");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody(
            "shopdemo", "Production", "Payments", "shop-host", "10.47.1.10",
            Service("api", [Port(8080)]),
            Service("Web-UI", [Port(8443, protocol: "tcp")]));

        var preview = await PostOkAsync(client, PreviewPath, body);

        CanApply(preview).Should().BeTrue();
        TextOf(SingleApplication(preview, "SHOPDEMO-API"), "appName").Should().Be("api",
            "a new application is named after the service as written in the scan, not the code");
        TextOf(SingleApplication(preview, "SHOPDEMO-WEB-UI"), "appName").Should().Be("Web-UI",
            "the service name keeps its case as written in the scan");

        var applied = await PostOkAsync(client, ScanPath, body);

        TextOf(SingleApplication(applied, "SHOPDEMO-API"), "appName").Should().Be("api");
        TextOf(SingleApplication(applied, "SHOPDEMO-WEB-UI"), "appName").Should().Be("Web-UI");
        var apps = await ReadApplicationsAsync(factory, owner);
        apps.Should().HaveCount(2);
        apps.Single(app => app.AppCode == "SHOPDEMO-API").AppName.Should().Be("api",
            "the stored name is the service name, not the application code");
        apps.Single(app => app.AppCode == "SHOPDEMO-WEB-UI").AppName.Should().Be("Web-UI");
    }

    [Fact]
    public async Task An_existing_application_keeps_its_stored_name_when_a_scan_meets_it()
    {
        var owner = NewUser("scan-appname-keep");
        await SeedDatacenterAsync(factory, owner);
        await SeedApplicationAsync(factory, owner, "SHOPDEMO-BILLING", "Billing Service");
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody(
            "shopdemo", "Production", "Payments", "shop-host", "10.47.1.20",
            Service("billing", [Port(8080)]));

        var preview = await PostOkAsync(client, PreviewPath, body);

        TextOf(SingleApplication(preview, "SHOPDEMO-BILLING"), "appName").Should().Be("Billing Service",
            "an existing application keeps its stored name");

        var applied = await PostOkAsync(client, ScanPath, body);

        TextOf(SingleApplication(applied, "SHOPDEMO-BILLING"), "appName").Should().Be("Billing Service");
        (await ReadApplicationsAsync(factory, owner)).Should().ContainSingle()
            .Which.AppName.Should().Be("Billing Service");
    }

    // ---------------- 2. Port conflict message names the holder by its code ----------------

    [Fact]
    public async Task A_port_held_by_another_application_names_it_by_its_code_in_the_conflict_message()
    {
        var owner = NewUser("scan-portname");
        var datacenterId = await SeedDatacenterAsync(factory, owner);
        var serverId = await SeedServerAsync(factory, owner, datacenterId, "shop-host", "10.47.2.10");
        var holderId = await SeedApplicationAsync(factory, owner, "SHOPDEMO-WEB", "Web Frontend");
        var holderPortId = await SeedPortAsync(factory, owner, serverId, holderId, 18080);
        using var client = await ClientAsync(factory, owner);
        var before = await ReadSnapshotAsync(factory, owner);
        var body = ScanBody(
            "shopdemo", "Production", "Payments", "shop-host", "10.47.2.10",
            Service("api", [Port(18080), Port(8080)]));

        var preview = await PostOkAsync(client, PreviewPath, body);

        CanApply(preview).Should().BeFalse();
        var conflict = SinglePort(preview, "SHOPDEMO-API", 18080);
        StateOf(conflict).Should().Be(ConflictState);
        ConflictMessage(conflict).Should().Be("Port 18080 is already assigned to SHOPDEMO-WEB.",
            "the conflict names the application holding the port by its code");
        StateOf(SinglePort(preview, "SHOPDEMO-API", 8080)).Should().Be(NewState,
            "a free port of the same scan stays new");
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before, "a conflicting preview writes nothing");

        var response = await client.PostAsJsonAsync(ScanPath, body);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await BodyAsync(response);
        problem.GetProperty("status").GetInt32().Should().Be(409);
        var scan = problem.GetProperty("scan");
        var appliedConflict = SinglePort(scan, "SHOPDEMO-API", 18080);
        StateOf(appliedConflict).Should().Be(ConflictState);
        ConflictMessage(appliedConflict).Should().Be("Port 18080 is already assigned to SHOPDEMO-WEB.");
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before, "a conflicting apply saves nothing");
        var holderPort = await ReadPortAsync(factory, holderPortId);
        holderPort.AppId.Should().Be(holderId);
    }

    [Fact]
    public async Task Another_owners_application_holding_the_same_port_is_not_named_in_the_answer()
    {
        var otherOwner = NewUser("scan-portname-other");
        var otherDatacenter = await SeedDatacenterAsync(factory, otherOwner);
        var otherServer = await SeedServerAsync(factory, otherOwner, otherDatacenter, "other-host", "10.47.2.20");
        var otherApp = await SeedApplicationAsync(factory, otherOwner, "SECRET-APP", "Secret App");
        await SeedPortAsync(factory, otherOwner, otherServer, otherApp, 18080);
        var otherBefore = await ReadSnapshotAsync(factory, otherOwner);

        var owner = NewUser("scan-portname-caller");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody(
            "shopdemo", "Production", "Payments", "shop-host", "10.47.2.20",
            Service("api", [Port(18080)]));

        var preview = await PostOkAsync(client, PreviewPath, body);

        CanApply(preview).Should().BeTrue("another owner's port is not part of the caller's catalog");
        var port = SinglePort(preview, "SHOPDEMO-API", 18080);
        StateOf(port).Should().Be(NewState);
        port.GetProperty("message").ValueKind.Should().Be(JsonValueKind.Null,
            "a new port carries no conflict message");
        preview.GetRawText().Should().NotContain("SECRET-APP",
            "the answer names only the caller's own data");

        var applied = await PostOkAsync(client, ScanPath, body);

        CanApply(applied).Should().BeTrue();
        StateOf(SinglePort(applied, "SHOPDEMO-API", 18080)).Should().Be(NewState);
        (await ReadPortsAsync(factory, owner)).Should().ContainSingle()
            .Which.PortNumber.Should().Be(18080);
        (await ReadSnapshotAsync(factory, otherOwner)).Should().Be(otherBefore,
            "the other owner's catalog is neither read into the answer nor changed");
    }
}
