using AuditNode.Application.DTOs;
using AuditNode.Application.Services;
using AuditNode.API.Security;
using AuditNode.Domain.Entities;
using ApplicationEntity = AuditNode.Domain.Entities.Application;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Repositories;
using AuditNode.Infrastructure.Security;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace AuditNode.Tests.Repositories;

/// <summary>
/// The list filters answer the same question search does — "does this owner use label X" — so a
/// grant that has run out must stop answering it there too. R3 fixed the search path and the
/// predicate was shared, but only search had a test; these cover the two list endpoints directly,
/// which is where the filter is applied for every ordinary page load.
/// </summary>
public sealed class CatalogLabelFilterTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// A live grant: the shared label is a valid filter, and it is what makes the resource visible
    /// at all in the shared view.
    /// </summary>
    [Fact]
    public async Task Server_list_filtered_by_a_granted_label_returns_the_shared_server()
    {
        await using var context = Context();
        var server = Server("owner", "list-granted");
        var label = BusinessLabel("owner", "granted");
        context.AddRange(server.Datacenter, server.Server, label);
        context.ServerLabels.Add(Link(server, label));
        context.LabelGrants.Add(Grant(label, "reader", LabelGrantPermissions.Viewer, expires: null));
        await context.SaveChangesAsync();

        var page = await Repository(context).GetServersAsync(
            "reader", new CatalogPageQuery(CatalogView.Shared, 10), Now, labelKey: "scope", labelValue: "granted");

        page.Items.Should().ContainSingle("the grant is live");
    }

    /// <summary>
    /// The same filter after that grant expires, on a server the caller can still see through a
    /// different, live grant.
    ///
    /// The second grant is what makes this a test of the filter. A server reachable only through the
    /// expired grant is already invisible to the shared view for an earlier reason — the row is
    /// filtered out before any label predicate runs — so asserting emptiness there would pass even
    /// with the expiry check removed from the label lookup. Keeping the row visible isolates the
    /// question to "does this label still match", which is the leak.
    /// </summary>
    [Fact]
    public async Task Server_list_filtered_by_an_expired_label_returns_nothing()
    {
        await using var context = Context();
        var server = Server("owner", "list-expired");
        var expired = BusinessLabel("owner", "expired");
        var live = BusinessLabel("owner", "live");
        context.AddRange(server.Datacenter, server.Server, expired, live);
        context.ServerLabels.AddRange(Link(server, expired), Link(server, live));
        context.LabelGrants.AddRange(
            Grant(expired, "reader", LabelGrantPermissions.Viewer, expires: Now.AddMinutes(-1)),
            Grant(live, "reader", LabelGrantPermissions.Viewer, expires: null));
        await context.SaveChangesAsync();

        var repository = Repository(context);

        var unfiltered = await repository.GetServersAsync(
            "reader", new CatalogPageQuery(CatalogView.Shared, 10), Now);
        unfiltered.Items.Should().ContainSingle("the live grant keeps the server visible");

        var filtered = await repository.GetServersAsync(
            "reader", new CatalogPageQuery(CatalogView.Shared, 10), Now, labelKey: "scope", labelValue: "expired");
        filtered.Items.Should().BeEmpty("filtering by a label whose grant ran out must not match");
    }

    /// <summary>
    /// The owner is unaffected by grant bookkeeping on their own catalog: they read their own rows
    /// through the same filter and it must still match.
    /// </summary>
    [Fact]
    public async Task The_owner_still_filters_their_own_catalog_by_an_expired_label()
    {
        await using var context = Context();
        var server = Server("owner", "list-own");
        var label = BusinessLabel("owner", "own");
        context.AddRange(server.Datacenter, server.Server, label);
        context.ServerLabels.Add(Link(server, label));
        context.LabelGrants.Add(Grant(label, "reader", LabelGrantPermissions.Viewer, expires: Now.AddMinutes(-1)));
        await context.SaveChangesAsync();

        var page = await Repository(context).GetServersAsync(
            "owner", new CatalogPageQuery(CatalogView.Mine, 10), Now, labelKey: "scope", labelValue: "own");

        page.Items.Should().ContainSingle("the owner's own view never depended on a grant");
    }

    /// <summary>
    /// The application list has its own query with its own copy of the predicate, so it needs its own
    /// assertion rather than trusting that fixing one covers the other. As with servers, the row
    /// stays visible through a live grant so the assertion is about the filter and not about
    /// visibility.
    /// </summary>
    [Fact]
    public async Task Application_list_filtered_by_an_expired_label_returns_nothing()
    {
        await using var context = Context();
        var application = Application("owner", "list-app");
        var expired = BusinessLabel("owner", "app-expired");
        var live = BusinessLabel("owner", "app-live");
        context.AddRange(application, expired, live);
        context.ApplicationLabels.AddRange(Link(application, expired), Link(application, live));
        context.LabelGrants.AddRange(
            Grant(expired, "reader", LabelGrantPermissions.Viewer, expires: Now.AddMinutes(-1)),
            Grant(live, "reader", LabelGrantPermissions.Viewer, expires: null));
        await context.SaveChangesAsync();

        var repository = Repository(context);

        var unfiltered = await repository.GetApplicationsAsync(
            "reader", new CatalogPageQuery(CatalogView.Shared, 10), Now);
        unfiltered.Items.Should().ContainSingle("the live grant keeps the application visible");

        var filtered = await repository.GetApplicationsAsync(
            "reader", new CatalogPageQuery(CatalogView.Shared, 10), Now, labelKey: "scope", labelValue: "app-expired");
        filtered.Items.Should().BeEmpty("filtering by a label whose grant ran out must not match");
    }

    /// <summary>
    /// Paired with the one above: the same filter with a live grant does return the application,
    /// so the empty result is the expiry and not a broken filter.
    /// </summary>
    [Fact]
    public async Task Application_list_filtered_by_a_granted_label_returns_the_shared_application()
    {
        await using var context = Context();
        var server = Server("owner", "app-host-live");
        var application = Application("owner", "list-app-live");
        var label = BusinessLabel("owner", "app-granted");
        context.AddRange(server.Datacenter, server.Server, application, label);
        context.ApplicationLabels.Add(Link(application, label));
        context.LabelGrants.Add(Grant(label, "reader", LabelGrantPermissions.Viewer, expires: null));
        await context.SaveChangesAsync();

        var page = await Repository(context).GetApplicationsAsync(
            "reader", new CatalogPageQuery(CatalogView.Shared, 10), Now, labelKey: "scope", labelValue: "app-granted");

        page.Items.Should().ContainSingle("the grant is live");
    }

    private static GlobalCatalogRepository Repository(AuditDbContext context) =>
        new(context, new CatalogCursorCodec(
            new DataProtectionCatalogCursorProtector(new EphemeralDataProtectionProvider())));

    private static AuditDbContext Context()
    {
        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AuditDbContext(options);
    }

    private static ServerCtx Server(string owner, string hostname)
    {
        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Name = $"{hostname}-dc", Location = hostname,
        };
        return new ServerCtx(datacenter, new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, DatacenterId = datacenter.Id,
            Hostname = hostname, OsType = "linux", Environment = "prod", Status = "active",
            IpAddress = "10.0.0.1",
        });
    }

    private sealed record ServerCtx(Datacenter Datacenter, Server Server);

    private static ApplicationEntity Application(string owner, string name)
    {
        return new ApplicationEntity
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, AppCode = name, AppName = name,
            OwnerTeam = "team", Risk = "low", Icon = "app", TechStack = "dotnet",
        };
    }

    private static Label BusinessLabel(string owner, string value) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, Kind = LabelKinds.Business,
        Key = "scope", Value = value,
    };

    private static ServerLabel Link(ServerCtx host, Label label) =>
        new() { ServerId = host.Server.Id, LabelId = label.Id, OwnerUserId = label.OwnerUserId! };

    private static ApplicationLabel Link(ApplicationEntity application, Label label) =>
        new() { ApplicationId = application.Id, LabelId = label.Id, OwnerUserId = label.OwnerUserId! };

    private static LabelGrant Grant(Label label, string grantee, string permission, DateTime? expires) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = label.OwnerUserId!, LabelId = label.Id, Label = label,
        GranteeUserId = grantee, Permission = permission,
        CreatedByUserId = label.OwnerUserId!, CreatedAt = Now.AddDays(-1), UpdatedAt = Now.AddDays(-1),
        ExpiresAt = expires,
    };
}
