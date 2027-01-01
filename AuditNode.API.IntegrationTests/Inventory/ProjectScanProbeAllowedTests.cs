using AuditNode.API.IntegrationTests.Fixtures;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using static AuditNode.API.IntegrationTests.Inventory.ProjectScanImportTestData;

namespace AuditNode.API.IntegrationTests.Inventory;

/// <summary>
/// Each port in a scan answer says whether its address is inside RuntimeProbe:AllowedRanges,
/// independent of the probe switch the scan asked for.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ProjectScanProbeAllowedTests(ProjectScanAllowedRangeFactory factory)
    : IClassFixture<ProjectScanAllowedRangeFactory>
{
    [Fact]
    public async Task Port_probe_allowed_follows_the_configured_allowed_ranges()
    {
        var owner = NewUser("scan-allowed");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);

        var inside = await PostOkAsync(client, PreviewPath, ScanBody(
            "billing", "Production", "Payments", "inside-host", "10.40.9.10",
            Service("api", [Port(8080, probe: true)])));
        var outside = await PostOkAsync(client, PreviewPath, ScanBody(
            "billing", "Production", "Payments", "outside-host", "10.40.10.10",
            Service("api", [Port(9090)])));

        SinglePort(inside, "BILLING-API", 8080).GetProperty("probeAllowed").GetBoolean()
            .Should().BeTrue("10.40.9.10 is inside 10.40.9.0/24");
        SinglePort(outside, "BILLING-API", 9090).GetProperty("probeAllowed").GetBoolean()
            .Should().BeFalse("10.40.10.10 is outside 10.40.9.0/24");
    }
}

/// <summary>A host whose RuntimeProbe:AllowedRanges names one range, with the prober switched off.</summary>
public sealed class ProjectScanAllowedRangeFactory()
    : AuditNodeWebApplicationFactory(TestDatabase.RequireConnectionString())
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("RuntimeProbe:AllowedRanges:0", "10.40.9.0/24");
        builder.UseSetting("RuntimeProbe:RunProber", "false");
    }
}
