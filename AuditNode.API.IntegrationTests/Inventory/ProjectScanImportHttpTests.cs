using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using FluentAssertions;
using static AuditNode.API.IntegrationTests.Inventory.ProjectScanImportTestData;

namespace AuditNode.API.IntegrationTests.Inventory;

/// <summary>
/// A project scan adds the servers, applications, ports and dependencies it found to the caller's
/// own catalog: <c>POST /api/v1/inventory/scan/preview</c> reports what would happen and
/// <c>POST /api/v1/inventory/scan</c> does it. Both take
/// <c>{ project, environment, ownerTeam, server { hostname, ipAddress }, services [{ name,
/// ports [{ number, protocol, probe, kind, httpPath }], dependsOn [{ service, port }] }] }</c>.
/// The answer is <c>{ canApply, servers [{ hostname, ipAddress, state }], applications [{ appCode,
/// appName, state }], ports [{ portMappingId, appCode, ipAddress, number, protocol, state,
/// probeEnabled, probeAllowed }], dependencies [{ sourceAppCode, destAppCode, port, state }],
/// missing [{ appCode, ipAddress, number }] }</c>. <c>state</c> is <c>new</c>, <c>unchanged</c> or
/// <c>conflict</c>; a conflict item carries a <c>message</c>; <c>portMappingId</c> is null in a
/// preview for a new port; a conflict on apply answers 409 with the same body under <c>scan</c>
/// in the problem details. A scan only adds: it never deletes an earlier service or dependency.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ProjectScanImportHttpTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    // ---------------- Preview ----------------

    [Fact]
    public async Task Preview_of_a_new_project_lists_every_item_as_new_and_writes_nothing()
    {
        var owner = NewUser("scan-preview");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.40.1.10",
            Service("api", [Port(8080, probe: true)], DependsOn("db", 5432)),
            Service("db", [Port(5432)]));
        var before = await ReadSnapshotAsync(factory, owner);

        var answer = await PostOkAsync(client, PreviewPath, body);

        CanApply(answer).Should().BeTrue();
        var server = SingleServer(answer, "10.40.1.10");
        TextOf(server, "hostname").Should().Be("billing-host");
        StateOf(server).Should().Be(NewState);
        Items(answer, "servers").Should().ContainSingle();

        Items(answer, "applications")
            .Select(item => (Code: TextOf(item, "appCode"), State: StateOf(item)))
            .Should().BeEquivalentTo([
                ("BILLING-API", NewState),
                ("BILLING-DB", NewState)]);
        foreach (var application in Items(answer, "applications"))
            TextOf(application, "appName").Should().NotBeNullOrWhiteSpace("the answer names each application");

        var apiPort = SinglePort(answer, "BILLING-API", 8080);
        TextOf(apiPort, "ipAddress").Should().Be("10.40.1.10");
        TextOf(apiPort, "protocol").Should().Be("TCP");
        StateOf(apiPort).Should().Be(NewState);
        apiPort.GetProperty("probeEnabled").GetBoolean().Should().BeTrue();
        apiPort.GetProperty("probeAllowed").GetBoolean()
            .Should().BeFalse("RuntimeProbe:AllowedRanges is empty on this host");
        apiPort.GetProperty("portMappingId").ValueKind.Should().Be(JsonValueKind.Null,
            "a preview has no port mapping id for a port it has not created");

        var dbPort = SinglePort(answer, "BILLING-DB", 5432);
        dbPort.GetProperty("portMappingId").ValueKind.Should().Be(JsonValueKind.Null);
        StateOf(dbPort).Should().Be(NewState);
        dbPort.GetProperty("probeEnabled").GetBoolean().Should().BeFalse();
        Items(answer, "ports").Should().HaveCount(2);

        var dependency = SingleDependency(answer, "BILLING-API", "BILLING-DB", 5432);
        StateOf(dependency).Should().Be(NewState);
        Items(answer, "dependencies").Should().ContainSingle();
        Items(answer, "missing").Should().BeEmpty();

        (await ReadSnapshotAsync(factory, owner)).Should().Be(before,
            "a preview must not write any row or create the owner catalog state");
    }

    // ---------------- Apply equals preview ----------------

    [Fact]
    public async Task Apply_creates_what_the_preview_listed_and_answers_the_same_states()
    {
        var owner = NewUser("scan-apply");
        var datacenterId = await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.40.1.20",
            Service("api", [Port(8080, probe: true)], DependsOn("db", 5432)),
            Service("db", [Port(5432)]));

        var preview = await PostOkAsync(client, PreviewPath, body);
        var response = await client.PostAsJsonAsync(ScanPath, body);
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "applying a scan that matches its preview answers 200");
        var applied = await BodyAsync(response);

        CanApply(applied).Should().BeTrue();
        Items(applied, "servers")
            .Select(item => (TextOf(item, "hostname"), TextOf(item, "ipAddress"), StateOf(item)))
            .Should().BeEquivalentTo(Items(preview, "servers")
                .Select(item => (TextOf(item, "hostname"), TextOf(item, "ipAddress"), StateOf(item))),
                "the applying scan reports the servers the preview listed");
        Items(applied, "applications")
            .Select(item => (TextOf(item, "appCode"), TextOf(item, "appName"), StateOf(item)))
            .Should().BeEquivalentTo(Items(preview, "applications")
                .Select(item => (TextOf(item, "appCode"), TextOf(item, "appName"), StateOf(item))),
                "the applying scan reports the applications the preview listed");
        Items(applied, "dependencies")
            .Select(item => (TextOf(item, "sourceAppCode"), TextOf(item, "destAppCode"),
                item.GetProperty("port").GetInt32(), StateOf(item)))
            .Should().BeEquivalentTo(Items(preview, "dependencies")
                .Select(item => (TextOf(item, "sourceAppCode"), TextOf(item, "destAppCode"),
                    item.GetProperty("port").GetInt32(), StateOf(item))));

        foreach (var previewPort in Items(preview, "ports"))
        {
            var appliedPort = SinglePort(
                applied, TextOf(previewPort, "appCode"), previewPort.GetProperty("number").GetInt32());
            StateOf(appliedPort).Should().Be(StateOf(previewPort));
            TextOf(appliedPort, "protocol").Should().Be(TextOf(previewPort, "protocol"));
            appliedPort.GetProperty("probeEnabled").GetBoolean()
                .Should().Be(previewPort.GetProperty("probeEnabled").GetBoolean());
            appliedPort.GetProperty("probeAllowed").GetBoolean()
                .Should().Be(previewPort.GetProperty("probeAllowed").GetBoolean());
            appliedPort.GetProperty("portMappingId").ValueKind.Should().Be(JsonValueKind.String,
                "an applying scan answers the mapping id of the port it created");
            appliedPort.GetProperty("portMappingId").GetGuid().Should().NotBe(Guid.Empty);
        }

        var server = (await ReadServersAsync(factory, owner)).Should().ContainSingle().Subject;
        server.Hostname.Should().Be("billing-host");
        server.IpAddress.Should().Be("10.40.1.20");
        server.Environment.Should().Be("Production");
        server.DatacenterId.Should().Be(datacenterId);

        var applications = await ReadApplicationsAsync(factory, owner);
        applications.Select(item => item.AppCode).Should().BeEquivalentTo(["BILLING-API", "BILLING-DB"]);
        applications.Should().OnlyContain(item => item.OwnerTeam == "Payments");
        var apiApp = applications.Single(item => item.AppCode == "BILLING-API");
        var dbApp = applications.Single(item => item.AppCode == "BILLING-DB");
        apiApp.AppName.Should().Be(TextOf(SingleApplication(applied, "BILLING-API"), "appName"));
        dbApp.AppName.Should().Be(TextOf(SingleApplication(applied, "BILLING-DB"), "appName"));

        var ports = await ReadPortsAsync(factory, owner);
        ports.Should().HaveCount(2);
        var apiPort = ports.Single(item => item.PortNumber == 8080);
        apiPort.AppId.Should().Be(apiApp.Id);
        apiPort.ServerId.Should().Be(server.Id);
        apiPort.Protocol.Should().Be("TCP");
        apiPort.ProbeEnabled.Should().BeTrue("the scan asks for probing on this new port");
        apiPort.Id.Should().Be(SinglePort(applied, "BILLING-API", 8080).GetProperty("portMappingId").GetGuid());
        var dbPort = ports.Single(item => item.PortNumber == 5432);
        dbPort.AppId.Should().Be(dbApp.Id);
        dbPort.ServerId.Should().Be(server.Id);
        dbPort.ProbeEnabled.Should().BeFalse();
        dbPort.Id.Should().Be(SinglePort(applied, "BILLING-DB", 5432).GetProperty("portMappingId").GetGuid());

        var dependency = (await ReadDependenciesAsync(factory, owner)).Should().ContainSingle().Subject;
        dependency.SourceAppId.Should().Be(apiApp.Id);
        dependency.DestAppId.Should().Be(dbApp.Id);
        dependency.DestPortId.Should().Be(dbPort.Id);
        dependency.ExternalServiceId.Should().BeNull();

        var apiLabels = await ReadApplicationLabelsAsync(factory, apiApp.Id);
        var dbLabels = await ReadApplicationLabelsAsync(factory, dbApp.Id);
        apiLabels.Should().ContainSingle(
            label => label.Key == "project" && label.Value.Equals("billing", StringComparison.OrdinalIgnoreCase),
            "each scanned application gets the label project: <name>");
        dbLabels.Should().ContainSingle(
            label => label.Key == "project" && label.Value.Equals("billing", StringComparison.OrdinalIgnoreCase));
        apiLabels.Single().LabelId.Should().Be(dbLabels.Single().LabelId,
            "one project label serves every application of the project");
        apiLabels.Single().Kind.Should().Be(LabelKinds.Business);
        (await CountServerLabelsAsync(factory, server.Id)).Should().Be(0,
            "the server gets no label, because one machine can hold several projects");

        (await ReadTopologyVersionAsync(factory, owner)).Should().Be(1,
            "the one new dependency raised the topology version once");
    }

    // ---------------- A second identical apply ----------------

    [Fact]
    public async Task Applying_the_same_scan_again_and_previewing_it_report_only_unchanged()
    {
        var owner = NewUser("scan-repeat");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.40.1.30",
            Service("api", [Port(8080, probe: true)], DependsOn("db", 5432)),
            Service("db", [Port(5432)]));

        var first = await PostOkAsync(client, ScanPath, body);
        var before = await ReadSnapshotAsync(factory, owner);
        before.TopologyVersion.Should().Be(1);
        var ids = Items(first, "ports").ToDictionary(
            item => (TextOf(item, "appCode"), item.GetProperty("number").GetInt32()),
            item => item.GetProperty("portMappingId").GetGuid());

        var preview = await PostOkAsync(client, PreviewPath, body);
        CanApply(preview).Should().BeTrue();
        StateOf(SingleServer(preview, "10.40.1.30")).Should().Be(UnchangedState);
        Items(preview, "applications").Should().OnlyContain(item => StateOf(item) == UnchangedState);
        Items(preview, "dependencies").Should().OnlyContain(item => StateOf(item) == UnchangedState);
        Items(preview, "missing").Should().BeEmpty();
        foreach (var port in Items(preview, "ports"))
        {
            StateOf(port).Should().Be(UnchangedState);
            port.GetProperty("portMappingId").GetGuid().Should()
                .Be(ids[(TextOf(port, "appCode"), port.GetProperty("number").GetInt32())],
                    "a preview of a port that exists reports its stored mapping id");
        }

        var second = await PostOkAsync(client, ScanPath, body);
        CanApply(second).Should().BeTrue();
        StateOf(SingleServer(second, "10.40.1.30")).Should().Be(UnchangedState);
        Items(second, "applications").Should().OnlyContain(item => StateOf(item) == UnchangedState);
        Items(second, "ports").Should().OnlyContain(item => StateOf(item) == UnchangedState);
        Items(second, "dependencies").Should().OnlyContain(item => StateOf(item) == UnchangedState);
        foreach (var port in Items(second, "ports"))
        {
            port.GetProperty("portMappingId").GetGuid().Should()
                .Be(ids[(TextOf(port, "appCode"), port.GetProperty("number").GetInt32())]);
        }

        (await ReadSnapshotAsync(factory, owner)).Should().Be(before,
            "a second identical apply changes nothing and raises no version");
    }

    // ---------------- Existing dependencies kept ----------------

    [Fact]
    public async Task Existing_dependencies_inside_and_outside_the_project_stay_and_a_new_one_raises_the_version_once()
    {
        var owner = NewUser("scan-deps");
        var datacenterId = await SeedDatacenterAsync(factory, owner);
        var serverId = await SeedServerAsync(factory, owner, datacenterId, "billing-host", "10.40.1.40");
        var apiId = await SeedApplicationAsync(factory, owner, "BILLING-API", "Billing API");
        var dbId = await SeedApplicationAsync(factory, owner, "BILLING-DB", "Billing DB");
        var legacyId = await SeedApplicationAsync(factory, owner, "LEGACY-CORE", "Legacy Core");
        var apiPortId = await SeedPortAsync(factory, owner, serverId, apiId, 8080);
        var dbPortId = await SeedPortAsync(factory, owner, serverId, dbId, 5432);
        var legacyPortId = await SeedPortAsync(factory, owner, serverId, legacyId, 9000);
        var insideDependency = await SeedDependencyAsync(factory, owner, apiId, dbId, dbPortId);
        var outsideDependency = await SeedDependencyAsync(factory, owner, legacyId, apiId, apiPortId);
        await SetTopologyVersionAsync(factory, owner, 4);
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.40.1.40",
            Service("api", [Port(8080)], DependsOn("db", 5432), DependsOn("cache", 6379)),
            Service("db", [Port(5432)]),
            Service("cache", [Port(6379)]));

        var preview = await PostOkAsync(client, PreviewPath, body);
        StateOf(SingleDependency(preview, "BILLING-API", "BILLING-DB", 5432)).Should().Be(UnchangedState);
        StateOf(SingleDependency(preview, "BILLING-API", "BILLING-CACHE", 6379)).Should().Be(NewState);

        var applied = await PostOkAsync(client, ScanPath, body);
        StateOf(SingleDependency(applied, "BILLING-API", "BILLING-DB", 5432)).Should().Be(UnchangedState);
        StateOf(SingleDependency(applied, "BILLING-API", "BILLING-CACHE", 6379)).Should().Be(NewState);
        StateOf(SingleApplication(applied, "BILLING-API")).Should().Be(UnchangedState);
        StateOf(SingleApplication(applied, "BILLING-DB")).Should().Be(UnchangedState);
        StateOf(SingleApplication(applied, "BILLING-CACHE")).Should().Be(NewState);

        var dependencies = await ReadDependenciesAsync(factory, owner);
        dependencies.Should().HaveCount(3);
        dependencies.Should().ContainSingle(row => row.Id == insideDependency).Which
            .Should().Be(new DependencyRow(insideDependency, apiId, dbId, dbPortId, null));
        dependencies.Should().ContainSingle(row => row.Id == outsideDependency).Which
            .Should().Be(new DependencyRow(outsideDependency, legacyId, apiId, apiPortId, null),
                "a dependency from outside the project stays exactly as it was");

        var cacheApp = (await ReadApplicationsAsync(factory, owner)).Single(row => row.AppCode == "BILLING-CACHE");
        var cachePort = (await ReadPortsAsync(factory, owner)).Single(row => row.PortNumber == 6379);
        var newDependency = dependencies.Single(row => row.SourceAppId == apiId && row.DestAppId == cacheApp.Id);
        newDependency.DestPortId.Should().Be(cachePort.Id);
        (await ReadTopologyVersionAsync(factory, owner)).Should().Be(5,
            "the one new dependency raised the topology version once");

        var again = await PostOkAsync(client, ScanPath, body);
        Items(again, "dependencies").Should().OnlyContain(item => StateOf(item) == UnchangedState);
        (await ReadDependenciesAsync(factory, owner)).Should().HaveCount(3);
        (await ReadTopologyVersionAsync(factory, owner)).Should().Be(5);
    }

    // ---------------- Port conflict ----------------

    [Fact]
    public async Task A_port_held_by_another_application_is_a_conflict_and_nothing_is_saved()
    {
        var owner = NewUser("scan-conflict");
        var datacenterId = await SeedDatacenterAsync(factory, owner);
        var serverId = await SeedServerAsync(factory, owner, datacenterId, "shared-host", "10.40.1.50");
        var otherAppId = await SeedApplicationAsync(factory, owner, "OTHER-APP", "Other App", "Core");
        var otherPortId = await SeedPortAsync(factory, owner, serverId, otherAppId, 8080);
        await SetTopologyVersionAsync(factory, owner, 2);
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody(
            "billing", "Production", "Payments", "shared-host", "10.40.1.50",
            Service("api", [Port(8080)]),
            Service("web", [Port(3000)]));
        var before = await ReadSnapshotAsync(factory, owner);

        var preview = await PostOkAsync(client, PreviewPath, body);
        CanApply(preview).Should().BeFalse("the answer lists a conflict");
        StateOf(SingleServer(preview, "10.40.1.50")).Should().Be(UnchangedState);
        var conflict = SinglePort(preview, "BILLING-API", 8080);
        StateOf(conflict).Should().Be(ConflictState);
        ConflictMessage(conflict).Should().NotBeNullOrWhiteSpace();
        StateOf(SinglePort(preview, "BILLING-WEB", 3000)).Should().Be(NewState);
        Items(preview, "dependencies").Should().BeEmpty();
        Items(preview, "missing").Should().BeEmpty();
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before, "a conflicting preview writes nothing");

        var response = await client.PostAsJsonAsync(ScanPath, body);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "an applying scan with a conflict answers 409");
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        var problem = await BodyAsync(response);
        problem.GetProperty("status").GetInt32().Should().Be(409);
        problem.TryGetProperty("scan", out var scan).Should().BeTrue(
            "the 409 carries the scan answer under 'scan', as the inventory import does under 'import'");
        scan.ValueKind.Should().Be(JsonValueKind.Object);
        CanApply(scan).Should().BeFalse();
        var appliedConflict = SinglePort(scan, "BILLING-API", 8080);
        StateOf(appliedConflict).Should().Be(ConflictState);
        ConflictMessage(appliedConflict).Should().NotBeNullOrWhiteSpace();
        StateOf(SinglePort(scan, "BILLING-WEB", 3000)).Should().Be(NewState);

        (await ReadSnapshotAsync(factory, owner)).Should().Be(before,
            "a conflicting apply saves nothing at all");
        (await ReadApplicationsAsync(factory, owner)).Select(row => row.AppCode)
            .Should().BeEquivalentTo(["OTHER-APP"]);
        (await ReadPortsAsync(factory, owner)).Should().ContainSingle().Which.Id.Should().Be(otherPortId);
    }

    // ---------------- Monitoring settings kept ----------------

    [Fact]
    public async Task A_rescan_never_changes_the_probe_settings_of_an_existing_port()
    {
        var owner = NewUser("scan-probe");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var firstBody = ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.40.1.70",
            Service("api", [
                Port(8080, probe: true, kind: ProbeKinds.Http, httpPath: "/health"),
                Port(9090, probe: true)]));

        var first = await PostOkAsync(client, ScanPath, firstBody);
        var httpPortId = SinglePort(first, "BILLING-API", 8080).GetProperty("portMappingId").GetGuid();
        var tcpPortId = SinglePort(first, "BILLING-API", 9090).GetProperty("portMappingId").GetGuid();
        SinglePort(first, "BILLING-API", 8080).GetProperty("probeEnabled").GetBoolean().Should().BeTrue();
        SinglePort(first, "BILLING-API", 9090).GetProperty("probeEnabled").GetBoolean().Should().BeTrue();
        var storedHttp = await ReadPortAsync(factory, httpPortId);
        storedHttp.ProbeEnabled.Should().BeTrue();
        storedHttp.ProbeKind.Should().Be(ProbeKinds.Http);
        storedHttp.ProbeHttpPath.Should().Be("/health");
        var storedTcp = await ReadPortAsync(factory, tcpPortId);
        storedTcp.ProbeEnabled.Should().BeTrue();
        storedTcp.ProbeKind.Should().Be(ProbeKinds.Tcp);
        storedTcp.ProbeHttpPath.Should().BeNull();

        // The owner switches monitoring off by hand; a rescan that asks for it again leaves it off.
        await SetProbeEnabledAsync(factory, httpPortId, false);

        var second = await PostOkAsync(client, ScanPath, firstBody);
        var resentHttp = SinglePort(second, "BILLING-API", 8080);
        StateOf(resentHttp).Should().Be(UnchangedState);
        resentHttp.GetProperty("probeEnabled").GetBoolean().Should().BeFalse("the port was switched off by hand");
        StateOf(SinglePort(second, "BILLING-API", 9090)).Should().Be(UnchangedState);

        var thirdBody = ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.40.1.70",
            Service("api", [
                Port(8080, probe: true, kind: ProbeKinds.Tcp),
                Port(9090, probe: false)]));
        var third = await PostOkAsync(client, ScanPath, thirdBody);
        var asked = SinglePort(third, "BILLING-API", 8080);
        StateOf(asked).Should().Be(UnchangedState);
        asked.GetProperty("probeEnabled").GetBoolean()
            .Should().BeFalse("the probe settings of a port that exists stay as stored");
        var kept = SinglePort(third, "BILLING-API", 9090);
        StateOf(kept).Should().Be(UnchangedState);
        kept.GetProperty("probeEnabled").GetBoolean().Should().BeTrue("a rescan never switches monitoring off");

        var afterHttp = await ReadPortAsync(factory, httpPortId);
        afterHttp.ProbeEnabled.Should().BeFalse();
        afterHttp.ProbeKind.Should().Be(ProbeKinds.Http, "a rescan never changes the probe kind of an existing port");
        afterHttp.ProbeHttpPath.Should().Be("/health");
        var afterTcp = await ReadPortAsync(factory, tcpPortId);
        afterTcp.ProbeEnabled.Should().BeTrue();
        afterTcp.ProbeKind.Should().Be(ProbeKinds.Tcp);
    }

    // ---------------- Missing ports kept ----------------

    [Fact]
    public async Task A_service_left_out_of_a_rescan_is_reported_missing_and_stays_in_the_catalog()
    {
        var owner = NewUser("scan-missing");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        await PostOkAsync(client, ScanPath, ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.40.1.60",
            Service("api", [Port(8080)]),
            Service("web", [Port(3000)])));
        var webApp = (await ReadApplicationsAsync(factory, owner)).Single(row => row.AppCode == "BILLING-WEB");
        var webPort = (await ReadPortsAsync(factory, owner)).Single(row => row.PortNumber == 3000);

        var narrowedBody = ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.40.1.60",
            Service("api", [Port(8080)]));

        var preview = await PostOkAsync(client, PreviewPath, narrowedBody);
        CanApply(preview).Should().BeTrue("missing is information only");
        var missing = SingleMissing(preview, "BILLING-WEB", 3000);
        TextOf(missing, "ipAddress").Should().Be("10.40.1.60");
        Items(preview, "missing").Should().ContainSingle();
        StateOf(SinglePort(preview, "BILLING-API", 8080)).Should().Be(UnchangedState);

        var applied = await PostOkAsync(client, ScanPath, narrowedBody);
        CanApply(applied).Should().BeTrue();
        TextOf(SingleMissing(applied, "BILLING-WEB", 3000), "ipAddress").Should().Be("10.40.1.60");

        (await ReadApplicationsAsync(factory, owner)).Should()
            .ContainSingle(row => row.Id == webApp.Id && row.AppCode == "BILLING-WEB",
                "a removed service stays in the catalog");
        (await ReadPortsAsync(factory, owner)).Should()
            .ContainSingle(row => row.Id == webPort.Id && row.PortNumber == 3000,
                "a missing port is information only and is never deleted");
    }

    // ---------------- Owner isolation and authentication ----------------

    [Fact]
    public async Task Another_owners_rows_with_the_same_ip_and_code_are_neither_read_nor_changed()
    {
        var otherOwner = NewUser("scan-owner-a");
        var datacenterA = await SeedDatacenterAsync(factory, otherOwner);
        var serverA = await SeedServerAsync(factory, otherOwner, datacenterA, "shared-host", "10.40.1.80");
        var appA = await SeedApplicationAsync(factory, otherOwner, "BILLING-API", "Owner A API");
        var portA = await SeedPortAsync(factory, otherOwner, serverA, appA, 8080);
        await SetTopologyVersionAsync(factory, otherOwner, 7);
        var otherSnapshot = await ReadSnapshotAsync(factory, otherOwner);

        var owner = NewUser("scan-owner-b");
        var datacenterB = await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.40.1.80",
            Service("api", [Port(8080)]));

        var preview = await PostOkAsync(client, PreviewPath, body);
        CanApply(preview).Should().BeTrue("the other owner's rows do not conflict with this catalog");
        var server = SingleServer(preview, "10.40.1.80");
        TextOf(server, "hostname").Should().Be("billing-host");
        StateOf(server).Should().Be(NewState);
        StateOf(SingleApplication(preview, "BILLING-API")).Should().Be(NewState);
        var port = SinglePort(preview, "BILLING-API", 8080);
        StateOf(port).Should().Be(NewState);
        port.GetProperty("portMappingId").ValueKind.Should().Be(JsonValueKind.Null);
        Items(preview, "missing").Should().BeEmpty();

        var applied = await PostOkAsync(client, ScanPath, body);
        StateOf(SinglePort(applied, "BILLING-API", 8080)).Should().Be(NewState);

        var servers = await ReadServersAsync(factory, owner);
        var ownServer = servers.Should().ContainSingle().Subject;
        ownServer.Hostname.Should().Be("billing-host");
        ownServer.IpAddress.Should().Be("10.40.1.80");
        ownServer.DatacenterId.Should().Be(datacenterB);
        ownServer.Id.Should().NotBe(serverA, "the scan adds the caller's own server row");
        var ownApp = (await ReadApplicationsAsync(factory, owner)).Should().ContainSingle().Subject;
        ownApp.AppCode.Should().Be("BILLING-API");
        ownApp.Id.Should().NotBe(appA);
        var ownPort = (await ReadPortsAsync(factory, owner)).Should().ContainSingle().Subject;
        ownPort.PortNumber.Should().Be(8080);
        ownPort.Id.Should().NotBe(portA);
        ownPort.AppId.Should().Be(ownApp.Id);

        (await ReadSnapshotAsync(factory, otherOwner)).Should().Be(otherSnapshot,
            "another owner's catalog is neither read nor changed");
        (await ReadServersAsync(factory, otherOwner)).Should().ContainSingle().Which.Hostname
            .Should().Be("shared-host");
        (await ReadApplicationsAsync(factory, otherOwner)).Should().ContainSingle().Which.AppName
            .Should().Be("Owner A API");
        (await ReadPortsAsync(factory, otherOwner)).Should().ContainSingle().Which.Id.Should().Be(portA);
    }

    [Theory]
    [InlineData(PreviewPath)]
    [InlineData(ScanPath)]
    public async Task Both_scan_routes_answer_401_without_a_token(string path)
    {
        using var client = factory.CreateHttpsClient();
        var body = ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.40.1.90",
            Service("api", [Port(8080)]));

        var response = await client.PostAsJsonAsync(path, body);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---------------- Limits of the import ----------------

    [Theory]
    [InlineData(PreviewPath)]
    [InlineData(ScanPath)]
    public async Task A_scan_with_an_over_long_field_is_refused_without_writing(string path)
    {
        var owner = NewUser("scan-limits");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var before = await ReadSnapshotAsync(factory, owner);
        var body = ScanBody(
            new string('p', 300), "Production", "Payments", "billing-host", "10.40.1.91",
            Service("api", [Port(8080)]));

        var response = await client.PostAsJsonAsync(path, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "FieldLimits bound the fields of a scan as they do for the inventory import");
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before);
    }

    [Theory]
    [InlineData(PreviewPath)]
    [InlineData(ScanPath)]
    public async Task A_scan_with_more_rows_than_the_import_limit_is_refused_without_writing(string path)
    {
        var owner = NewUser("scan-rows");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var before = await ReadSnapshotAsync(factory, owner);
        var services = Enumerable.Range(0, 5001)
            .Select(index => Service($"svc{index}", [Port(8000 + index)]))
            .ToArray();
        var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.40.1.92", services);

        var response = await client.PostAsJsonAsync(path, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a scan carries no more rows than an inventory import (5000)");
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before);
    }
}
