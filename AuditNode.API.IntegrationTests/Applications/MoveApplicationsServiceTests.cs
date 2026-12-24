using System.Data.Common;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using AppEntity = AuditNode.Domain.Entities.Application;
using static AuditNode.API.IntegrationTests.Applications.MoveApplicationsTestData;

namespace AuditNode.API.IntegrationTests.Applications;

/// <summary>
/// Service-level cases for the move write path, driven through a stand-in mutation coordinator that
/// changes the deployment before the mutation runs. A deployment that changed server after the
/// rights check makes the move start over with a fresh check, and twice makes it refuse with the
/// current item list; a holder inserted right before the save is caught by the unique index and
/// answered with 409 naming the holder.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class MoveApplicationsServiceTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    [Fact]
    public async Task A_move_that_finds_the_mapping_on_a_server_that_was_not_checked_moves_nothing_and_answers_403()
    {
        var catalog = await SeedCatalogAsync(factory);
        var editor = NewUser("move-editor-race");
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, editor, LabelGrantPermissions.Editor,
            [catalog.AppOneId], [catalog.SourceOneId, catalog.TargetId]);
        var coordinator = new StandInCoordinator(async call =>
        {
            if (call > 1) return;
            await SetStoredServerAsync(catalog.MappingOneId, catalog.SourceTwoId);
        });

        var result = await MoveAsync(editor, coordinator, catalog.TargetId, catalog.MappingOneId);

        result.Status.Should().Be(MoveDeploymentsStatus.Forbidden,
            "the server holding the deployment changed after the rights check and the editor cannot edit it");
        var stored = await ReadMappingAsync(factory, catalog.MappingOneId);
        stored.ServerId.Should().Be(catalog.SourceTwoId, "the move changes nothing when the source server was not checked");
        stored.PortNumber.Should().Be(PortOne);
    }

    [Fact]
    public async Task A_move_that_sees_the_holding_server_change_twice_answers_409_with_the_current_item_list()
    {
        var catalog = await SeedCatalogAsync(factory);
        var coordinator = new StandInCoordinator(async call =>
        {
            await SetStoredServerAsync(catalog.MappingOneId, call == 1 ? catalog.SourceTwoId : catalog.SourceOneId);
        });

        var result = await MoveAsync(catalog.Owner, coordinator, catalog.TargetId, catalog.MappingOneId);

        result.Status.Should().Be(MoveDeploymentsStatus.Conflict,
            "a deployment that changed server twice while the move was checking is refused");
        result.Response.Should().NotBeNull();
        var item = result.Response!.Items.Should().ContainSingle().Subject;
        item.PortMappingId.Should().Be(catalog.MappingOneId);
        item.CurrentServerId.Should().Be(catalog.SourceOneId, "the item list describes where the deployment is now");
        var stored = await ReadMappingAsync(factory, catalog.MappingOneId);
        stored.ServerId.Should().Be(catalog.SourceOneId, "the refused move changes nothing");
        stored.PortNumber.Should().Be(PortOne);
    }

    [Fact]
    public async Task A_move_that_loses_the_unique_index_race_answers_409_naming_the_holding_application()
    {
        var catalog = await SeedCatalogAsync(factory);
        var inserted = false;
        var interceptor = new BeforeSaveInterceptor(async () =>
        {
            if (inserted) return;
            inserted = true;
            await using var scope = factory.Services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            var holderApp = new AppEntity
            {
                Id = Guid.NewGuid(), OwnerUserId = catalog.Owner, AppCode = "MOVE-RACE-HOLDER", AppName = "RaceHolder",
                OwnerTeam = "core", Risk = "LOW", Icon = string.Empty, TechStack = "dotnet"
            };
            database.AddRange(holderApp, new PortMapping
            {
                Id = Guid.NewGuid(), OwnerUserId = catalog.Owner, ServerId = catalog.TargetId, AppId = holderApp.Id,
                PortNumber = 9081, Protocol = "TCP", ProbeEnabled = false, ProbeKind = ProbeKinds.Tcp
            });
            await database.SaveChangesAsync();
        });
        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseNpgsql(TestDatabase.RequireConnectionString())
            .AddInterceptors(interceptor)
            .Options;
        await using var context = new AuditDbContext(options);
        var user = new FixedUser(catalog.Owner);
        var service = new DeploymentMoveService(
            context,
            new LabelAccessService(context, user, TimeProvider.System),
            new StandInCoordinator(),
            user,
            new DeploymentMoveGraphAdjuster());

        var result = await service.MoveAsync(new MoveDeploymentsRequestDto
        {
            TargetServerId = catalog.TargetId,
            Items = [new MoveDeploymentItemDto { PortMappingId = catalog.MappingOneId, PortNumber = 9081 }]
        });

        result.Status.Should().Be(MoveDeploymentsStatus.Conflict, "the unique index is the last guard and answers 409, not 500");
        var item = result.Response!.Items.Should().ContainSingle().Subject;
        item.PortMappingId.Should().Be(catalog.MappingOneId);
        item.Conflict.Should().Be(MoveConflictKinds.PortInUse);
        item.ConflictApplicationName.Should().Be("RaceHolder");
        var stored = await ReadMappingAsync(factory, catalog.MappingOneId);
        stored.ServerId.Should().Be(catalog.SourceOneId, "the refused move changes nothing");
        stored.PortNumber.Should().Be(PortOne);
    }

    private async Task<MoveDeploymentsResult> MoveAsync(
        string owner, ILabelMutationCoordinator coordinator, Guid targetServerId, Guid portMappingId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var user = new FixedUser(owner);
        var service = new DeploymentMoveService(
            context,
            new LabelAccessService(context, user, TimeProvider.System),
            coordinator,
            user,
            new DeploymentMoveGraphAdjuster());
        return await service.MoveAsync(new MoveDeploymentsRequestDto
        {
            TargetServerId = targetServerId,
            Items = [new MoveDeploymentItemDto { PortMappingId = portMappingId }]
        });
    }

    private async Task SetStoredServerAsync(Guid portMappingId, Guid serverId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var mapping = await database.PortMappings.SingleAsync(item => item.Id == portMappingId);
        mapping.ServerId = serverId;
        await database.SaveChangesAsync();
    }

    private sealed class FixedUser(string userId) : ICurrentUserService
    {
        public string? UserId { get; } = userId;
    }

    private sealed class StandInCoordinator(Func<int, Task>? beforeMutation = null) : ILabelMutationCoordinator
    {
        private int _calls;

        public int Calls => _calls;

        public async Task<bool> ExecuteAsync(
            string ownerUserId,
            IReadOnlyCollection<Guid> requiredServerIds,
            IReadOnlyCollection<Guid> requiredApplicationIds,
            Func<CancellationToken, Task> mutation,
            CancellationToken cancellationToken = default)
        {
            _calls++;
            if (beforeMutation is not null) await beforeMutation(_calls);
            await mutation(cancellationToken);
            return true;
        }
    }

    private sealed class BeforeSaveInterceptor(Func<Task> beforeSave) : SaveChangesInterceptor
    {
        private bool _ran;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_ran)
            {
                _ran = true;
                await beforeSave();
            }
            return result;
        }
    }
}
