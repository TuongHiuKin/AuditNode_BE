using System.IdentityModel.Tokens.Jwt;
using System.Net;
using AuditNode.API.Hubs;
using AuditNode.API.Services;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests;

/// <summary>
/// The live channel carries the same visibility rule as the REST API: a connection exists only for
/// an authenticated user, and a change reaches only the users the catalog already shows the port
/// to. Access is re-read for every push, so a revoked grant stops updates on a connection that is
/// already open.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ProbeStatusHubTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Only_the_permitted_user_receives_a_status_change()
    {
        var owner = NewUser();
        var stranger = NewUser();
        var seeded = await SeedPortMappingAsync(owner);

        await using var ownerConnection = await ConnectAsync(await factory.CreateTokenAsync(owner));
        await using var strangerConnection = await ConnectAsync(await factory.CreateTokenAsync(stranger));

        var seenByOwner = new TaskCompletionSource<ProbeStatusChangeNotice>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var seenByStranger = new TaskCompletionSource<ProbeStatusChangeNotice>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ownerConnection.On<ProbeStatusChangeNotice>(SignalRProbeStatusPublisher.EventName, notice => seenByOwner.TrySetResult(notice));
        strangerConnection.On<ProbeStatusChangeNotice>(SignalRProbeStatusPublisher.EventName, notice => seenByStranger.TrySetResult(notice));

        var notice = ChangeNotice(seeded.PortMappingId);
        await PublishAsync(notice);

        var delivered = await seenByOwner.Task.WaitAsync(Wait);
        delivered.PortMappingId.Should().Be(seeded.PortMappingId);
        delivered.OldStatus.Should().Be(ProbeStatuses.Unknown);
        delivered.NewStatus.Should().Be(ProbeStatuses.Up);
        delivered.LatencyMs.Should().Be(7);

        await Task.Delay(TimeSpan.FromSeconds(1));
        seenByStranger.Task.IsCompleted.Should().BeFalse(
            "the stranger cannot read the port mapping, so no change may reach that connection");
    }

    [Fact]
    public async Task A_connection_without_a_token_is_refused()
    {
        await using var connection = BuildConnection(token: null);

        var connect = async () => await connection.StartAsync();

        await connect.Should().ThrowAsync<Exception>(
            "the hub is authenticated like the REST API and does not accept anonymous connections");
    }

    [Fact]
    public async Task The_negotiate_request_accepts_the_token_from_the_query_when_no_header_is_present()
    {
        var token = await factory.CreateTokenAsync(NewUser());

        using var client = factory.CreateHttpsClient();
        var anonymous = await client.PostAsync($"{ProbeStatusHub.Route}/negotiate?negotiateVersion=1", null);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var authorized = await client.PostAsync(
            $"{ProbeStatusHub.Route}/negotiate?negotiateVersion=1&access_token={Uri.EscapeDataString(token)}", null);
        authorized.StatusCode.Should().Be(
            HttpStatusCode.OK,
            "a browser cannot set a header on a WebSocket handshake, so the hub reads the token from the query");
    }

    [Fact]
    public async Task Access_revoked_while_connected_stops_further_changes()
    {
        var owner = NewUser();
        var viewer = NewUser();
        var seeded = await SeedPortMappingAsync(owner);
        await GrantBusinessLabelAsync(owner, viewer, seeded, LabelGrantPermissions.Viewer);

        await using var connection = await ConnectAsync(await factory.CreateTokenAsync(viewer));

        var received = new List<ProbeStatusChangeNotice>();
        using var firstArrived = new SemaphoreSlim(0);
        connection.On<ProbeStatusChangeNotice>(SignalRProbeStatusPublisher.EventName, notice =>
        {
            lock (received) received.Add(notice);
            firstArrived.Release();
        });

        await PublishAsync(ChangeNotice(seeded.PortMappingId));
        (await firstArrived.WaitAsync(Wait)).Should().BeTrue("the viewer grant covers the port mapping");

        await RevokeGrantsAsync(owner);
        await PublishAsync(ChangeNotice(seeded.PortMappingId, ProbeStatuses.Up, ProbeStatuses.Down, latencyMs: null));

        await Task.Delay(TimeSpan.FromSeconds(1));
        lock (received) received.Should().ContainSingle(
            "visibility is re-read for every push, not only when the connection opened");
    }

    [Fact]
    public async Task The_connection_is_closed_when_the_access_token_expires()
    {
        var user = NewUser();
        var issued = await factory.CreateTokenAsync(user);
        var claims = new JwtSecurityTokenHandler().ReadJwtToken(issued).Claims;
        var sessionId = Guid.Parse(claims.Single(claim => claim.Type == "sid").Value);
        var stamp = claims.Single(claim => claim.Type == "sst").Value;

        // The issuer's normal lifetime is minutes; this one expires while the test watches, which
        // is the only way to observe the server closing an open connection without waiting.
        var shortLived = factory.Tokens.CreateToken(
            user, sessionId: sessionId, securityStamp: stamp, expires: DateTime.UtcNow.AddSeconds(2));

        await using var connection = BuildConnection(shortLived);
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closed.TrySetResult(true);
            return Task.CompletedTask;
        };

        await connection.StartAsync();

        var closedInTime = await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(15))) == closed.Task;
        closedInTime.Should().BeTrue("the server closes the connection once the access token expires");
    }

    [Fact]
    public async Task Signing_out_of_one_session_closes_that_connection_and_keeps_the_other()
    {
        var user = NewUser();
        var seeded = await SeedPortMappingAsync(user);

        var firstToken = await factory.CreateTokenAsync(user);
        var secondToken = await factory.CreateTokenAsync(user);
        var firstSession = SessionIdOf(firstToken);

        await using var first = await ConnectAsync(firstToken);
        await using var second = await ConnectAsync(secondToken);

        var firstReceived = 0;
        var secondArrived = new SemaphoreSlim(0);
        first.On<ProbeStatusChangeNotice>(SignalRProbeStatusPublisher.EventName, _ =>
            Interlocked.Increment(ref firstReceived));
        second.On<ProbeStatusChangeNotice>(SignalRProbeStatusPublisher.EventName, _ => secondArrived.Release());

        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Closed += _ =>
        {
            closed.TrySetResult(true);
            return Task.CompletedTask;
        };

        // The same call the sign-out endpoint makes: the whole family behind one sign-in dies,
        // and the user's other device keeps its own family.
        await RevokeSessionAsync(firstSession);
        await PublishAsync(ChangeNotice(seeded.PortMappingId));

        (await secondArrived.WaitAsync(Wait)).Should().BeTrue("the second session is still live");
        var closedInTime = await Task.WhenAny(closed.Task, Task.Delay(Wait)) == closed.Task;
        closedInTime.Should().BeTrue("the signed-out session must not keep an open channel");
        Volatile.Read(ref firstReceived).Should().Be(0, "a dead session must not receive a change");
        second.State.Should().Be(HubConnectionState.Connected);
    }

    [Fact]
    public async Task Disabling_the_account_closes_the_connection_and_stops_the_changes()
    {
        var user = NewUser();
        var seeded = await SeedPortMappingAsync(user);

        await using var connection = await ConnectAsync(await factory.CreateTokenAsync(user));

        var received = 0;
        connection.On<ProbeStatusChangeNotice>(SignalRProbeStatusPublisher.EventName, _ =>
            Interlocked.Increment(ref received));

        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closed.TrySetResult(true);
            return Task.CompletedTask;
        };

        // The admin endpoint sets the flag and rotates the stamp together.
        await factory.SetLockedOutAsync(user);
        await PublishAsync(ChangeNotice(seeded.PortMappingId));

        var closedInTime = await Task.WhenAny(closed.Task, Task.Delay(Wait)) == closed.Task;
        closedInTime.Should().BeTrue("a disabled account must not keep an open channel");
        Volatile.Read(ref received).Should().Be(0, "a disabled account must not receive a change");
    }

    private static ProbeStatusChangeNotice ChangeNotice(
        Guid portMappingId,
        string oldStatus = ProbeStatuses.Unknown,
        string newStatus = ProbeStatuses.Up,
        int? latencyMs = 7) =>
        new(portMappingId, oldStatus, newStatus, latencyMs, DateTime.UtcNow, DateTime.UtcNow);

    private async Task PublishAsync(ProbeStatusChangeNotice notice)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IProbeStatusChangePublisher>();
        await publisher.PublishAsync(notice);
    }

    private static Guid SessionIdOf(string token) =>
        Guid.Parse(new JwtSecurityTokenHandler().ReadJwtToken(token).Claims
            .Single(claim => claim.Type == IdentityTokenIssuer.SessionIdClaim).Value);

    private async Task RevokeSessionAsync(Guid sessionId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRefreshTokenStore>();
        await store.RevokeFamilyAsync(sessionId);
    }

    private async Task<HubConnection> ConnectAsync(string token)
    {
        var connection = BuildConnection(token);
        await connection.StartAsync();
        return connection;
    }

    private HubConnection BuildConnection(string? token)
    {
        var url = new Uri($"https://localhost{ProbeStatusHub.Route}");
        return new HubConnectionBuilder()
            .WithUrl(url, options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                if (token is not null) options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
    }

    private static string NewUser() => $"hub-user-{Guid.NewGuid():N}";

    private async Task<SeededMapping> SeedPortMappingAsync(string ownerUserId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, Name = $"Hub lab {ownerUserId}", Location = "Test"
        };
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, DatacenterId = datacenter.Id,
            IpAddress = "127.0.0.1", Hostname = $"hub-lab-{Guid.NewGuid():N}", OsType = "Linux",
            Environment = "Test", Status = "Active"
        };
        var application = new AuditNode.Domain.Entities.Application
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, AppCode = $"HUB{Guid.NewGuid():N}"[..12],
            AppName = "Hub target", OwnerTeam = "core", Risk = "LOW", TechStack = "dotnet"
        };
        var mapping = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, ServerId = server.Id, AppId = application.Id,
            PortNumber = 8080, Protocol = "TCP", ProbeEnabled = true, ProbeKind = ProbeKinds.Tcp
        };

        database.AddRange(datacenter, server, application, mapping);
        await database.SaveChangesAsync();
        return new SeededMapping(mapping.Id, application.Id, server.Id);
    }

    private async Task GrantBusinessLabelAsync(
        string ownerUserId, string granteeUserId, SeededMapping seeded, string permission)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var label = new Label
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, Key = "team", Value = $"team-{Guid.NewGuid():N}",
            Kind = LabelKinds.Business
        };
        database.AddRange(
            label,
            new ApplicationLabel
            {
                OwnerUserId = ownerUserId, ApplicationId = seeded.ApplicationId, LabelId = label.Id
            },
            new ServerLabel
            {
                OwnerUserId = ownerUserId, ServerId = seeded.ServerId, LabelId = label.Id
            },
            new LabelGrant
            {
                Id = Guid.NewGuid(), OwnerUserId = ownerUserId, LabelId = label.Id, GranteeUserId = granteeUserId,
                Permission = permission, CreatedByUserId = ownerUserId
            });
        await database.SaveChangesAsync();
    }

    /// <summary>Removes the grants this test created, the way a label owner would.</summary>
    private async Task RevokeGrantsAsync(string ownerUserId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var grants = await database.LabelGrants
            .Where(grant => grant.OwnerUserId == ownerUserId)
            .ToListAsync();

        grants.Should().NotBeEmpty("the viewer grant added for this test is the one being revoked");
        database.LabelGrants.RemoveRange(grants);
        await database.SaveChangesAsync();
    }

    private sealed record SeededMapping(Guid PortMappingId, Guid ApplicationId, Guid ServerId);
}
