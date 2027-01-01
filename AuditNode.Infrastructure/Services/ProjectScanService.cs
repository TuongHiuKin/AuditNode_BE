using System.Data;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Application.Validators;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using AppEntity = AuditNode.Domain.Entities.Application;

namespace AuditNode.Infrastructure.Services;

/// <summary>
/// Plans and applies a project scan. A scan adds the servers, applications, ports and dependencies
/// it found; it never deletes or changes rows that already exist, except adding the business label
/// of the scanned project to an application that carries none yet.
/// </summary>
public class ProjectScanService : IProjectScanService
{
    private readonly AuditDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IOwnerLabelService _ownerLabels;
    private readonly ProbeAddressAllowList _allowList;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ProjectScanService> _logger;

    public ProjectScanService(
        AuditDbContext context,
        ICurrentUserService currentUser,
        IOwnerLabelService ownerLabels,
        ProbeAddressAllowList allowList,
        TimeProvider timeProvider,
        ILogger<ProjectScanService> logger)
    {
        _context = context;
        _currentUser = currentUser;
        _ownerLabels = ownerLabels;
        _allowList = allowList;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public Task<ProjectScanResult> PreviewAsync(
        ProjectScanRequestDto request, CancellationToken cancellationToken = default) =>
        RunAsync(request, apply: false, cancellationToken);

    public Task<ProjectScanResult> ApplyAsync(
        ProjectScanRequestDto request, CancellationToken cancellationToken = default) =>
        RunAsync(request, apply: true, cancellationToken);

    private async Task<ProjectScanResult> RunAsync(
        ProjectScanRequestDto request, bool apply, CancellationToken cancellationToken)
    {
        var actor = _currentUser.UserId;
        if (string.IsNullOrWhiteSpace(actor))
            return new(ProjectScanStatus.Invalid, Error: "An authenticated catalog owner is required.");

        var invalid = ProjectScanRequestRules.Validate(request);
        if (invalid is not null)
            return new(ProjectScanStatus.Invalid, Error: invalid);

        if (!apply)
        {
            var previewPlan = await BuildPlanAsync(actor, request, apply: false, cancellationToken);
            if (previewPlan.Error is not null)
                return new(ProjectScanStatus.Invalid, Error: previewPlan.Error);
            return new(ProjectScanStatus.Success, previewPlan.Answer);
        }

        for (var attempt = 0; ; attempt++)
        {
            var outcome = await TryApplyAsync(actor, request, cancellationToken);
            if (outcome.Retry && attempt == 0) continue;
            if (outcome.Retry) return new(ProjectScanStatus.Conflict, outcome.Answer);
            return outcome.Result!;
        }
    }

    private async Task<ApplyOutcome> TryApplyAsync(
        string actor, ProjectScanRequestDto request, CancellationToken cancellationToken)
    {
        IDbContextTransaction? transaction = null;
        ScanPlan? plan = null;
        try
        {
            if (_context.Database.IsRelational())
                transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            var ownerState = await LockOwnerStateAsync(actor, cancellationToken);
            plan = await BuildPlanAsync(actor, request, apply: true, cancellationToken);
            if (plan.Error is not null)
            {
                await RollbackAsync(transaction);
                return ApplyOutcome.Done(new(ProjectScanStatus.Invalid, Error: plan.Error));
            }
            if (plan.Answer is null || !plan.Answer.CanApply)
            {
                await RollbackAsync(transaction);
                return ApplyOutcome.Done(new(ProjectScanStatus.Conflict, plan.Answer));
            }

            await PersistAsync(actor, plan, ownerState, cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return ApplyOutcome.Done(new(ProjectScanStatus.Success, plan.Answer));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await RollbackAsync(transaction);
            _context.ChangeTracker.Clear();
            throw;
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            await RollbackAsync(transaction);
            _context.ChangeTracker.Clear();
            _logger.LogWarning(exception, "Project scan conflicted with a concurrent catalog change.");
            var answer = plan?.Answer ?? new ProjectScanAnswerDto();
            answer.CanApply = false;
            return ApplyOutcome.RetryWith(answer);
        }
        catch (Exception exception)
        {
            await RollbackAsync(transaction);
            _context.ChangeTracker.Clear();
            _logger.LogError(exception, "Project scan could not be applied.");
            return ApplyOutcome.Done(new(ProjectScanStatus.Failed, Error: "The project scan could not be saved."));
        }
        finally
        {
            if (transaction is not null) await transaction.DisposeAsync();
        }
    }

    /// <summary>Rolls back on a fresh token so a cancelled request still releases the transaction.</summary>
    private static async Task RollbackAsync(IDbContextTransaction? transaction)
    {
        if (transaction is null) return;
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            // A connection that already failed has nothing left to roll back.
        }
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private async Task<ScanPlan> BuildPlanAsync(
        string actor, ProjectScanRequestDto request, bool apply, CancellationToken cancellationToken)
    {
        var plan = new ScanPlan();
        var project = request.Project!.Trim();
        var environment = request.Environment!.Trim();
        var ownerTeam = request.OwnerTeam!.Trim();
        var hostname = request.Server!.Hostname!.Trim();
        var ipAddress = request.Server.IpAddress!.Trim();
        var services = request.Services ?? [];
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        var datacenter = await _context.Datacenters.AsNoTracking()
            .Where(item => item.OwnerUserId == actor)
            .OrderBy(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (datacenter is null)
            return ScanPlan.FromError("Your catalog does not have a datacenter.");

        var server = await _context.Servers.AsNoTracking()
            .FirstOrDefaultAsync(item => item.OwnerUserId == actor && item.IpAddress == ipAddress, cancellationToken);
        var existingPorts = server is null
            ? new List<PortMapping>()
            : await _context.PortMappings.AsNoTracking()
                .Where(item => item.OwnerUserId == actor && item.ServerId == server.Id)
                .ToListAsync(cancellationToken);
        var ownerApps = await _context.Applications.AsNoTracking()
            .Where(item => item.OwnerUserId == actor)
            .ToListAsync(cancellationToken);
        var projectLabels = await _context.Labels.AsNoTracking()
            .Where(item => item.OwnerUserId == actor && item.Key.ToLower() == "project")
            .ToListAsync(cancellationToken);
        var ownerAppIds = ownerApps.Select(item => item.Id).ToArray();
        var appLabelLinks = new List<AppLabelLink>();
        if (ownerAppIds.Length > 0)
        {
            appLabelLinks = await _context.ApplicationLabels.AsNoTracking()
                .Where(item => ownerAppIds.Contains(item.ApplicationId))
                .Select(item => new AppLabelLink(item.ApplicationId, item.LabelId))
                .ToListAsync(cancellationToken);
        }
        var existingDependencies = await _context.AppDependencies.AsNoTracking()
            .Where(item => item.OwnerUserId == actor)
            .ToListAsync(cancellationToken);

        var answer = new ProjectScanAnswerDto();
        var hasConflict = false;

        var serverEntity = server ?? new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = actor, DatacenterId = datacenter.Id,
            Hostname = hostname, IpAddress = ipAddress, Environment = environment,
            OsType = "Unknown", Status = "Active"
        };
        if (server is null) plan.NewServer = serverEntity;
        answer.Servers.Add(new ProjectScanServerResultDto
        {
            Hostname = serverEntity.Hostname,
            IpAddress = serverEntity.IpAddress,
            State = server is null ? ProjectScanStates.New : ProjectScanStates.Unchanged
        });

        var appsByCode = new Dictionary<string, AppEntity>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in ownerApps) appsByCode.TryAdd(app.AppCode.Trim(), app);
        var appsById = ownerApps.ToDictionary(app => app.Id);

        var labelsById = projectLabels.ToDictionary(label => label.Id, label => label.Value.Trim());
        var projectValuesByApp = new Dictionary<Guid, List<string>>();
        foreach (var link in appLabelLinks)
        {
            if (!labelsById.TryGetValue(link.LabelId, out var value)) continue;
            if (!projectValuesByApp.TryGetValue(link.ApplicationId, out var values))
            {
                values = [];
                projectValuesByApp[link.ApplicationId] = values;
            }
            values.Add(value);
        }

        var existingPortsByNumber = existingPorts.ToDictionary(port => port.PortNumber);
        var portsByNumber = new Dictionary<int, List<string>>();
        foreach (var service in services)
        {
            var name = service!.Name!.Trim();
            foreach (var port in service.Ports ?? [])
            {
                if (!portsByNumber.TryGetValue(port.Number, out var holders))
                {
                    holders = [];
                    portsByNumber[port.Number] = holders;
                }
                if (!holders.Contains(name, StringComparer.OrdinalIgnoreCase)) holders.Add(name);
            }
        }

        Label? projectLabel = projectLabels.FirstOrDefault(label =>
            label.Value.Trim().Equals(project, StringComparison.OrdinalIgnoreCase));
        void EnsureProjectLabel()
        {
            if (projectLabel is not null) return;
            projectLabel = new Label
            {
                Id = Guid.NewGuid(), OwnerUserId = actor, Key = "project", Value = project,
                Kind = LabelKinds.Business, IsProtected = false, CreatedAt = now, UpdatedAt = now
            };
            plan.NewProjectLabel = projectLabel;
        }

        var appByServiceName = new Dictionary<string, AppEntity>(StringComparer.OrdinalIgnoreCase);
        var appStateByServiceName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var portStateByKey = new Dictionary<string, PortPlan>(StringComparer.OrdinalIgnoreCase);

        foreach (var service in services)
        {
            var serviceName = service!.Name!.Trim();
            var appCode = $"{project}-{serviceName}".ToUpperInvariant();
            appsByCode.TryGetValue(appCode, out var existingApp);

            AppEntity appEntity;
            string appState;
            string? appMessage = null;
            var appName = serviceName;
            var needsProjectLabel = false;

            if (existingApp is null)
            {
                appEntity = new AppEntity
                {
                    Id = Guid.NewGuid(), OwnerUserId = actor, AppCode = appCode, AppName = serviceName,
                    OwnerTeam = ownerTeam, Risk = "LOW", Icon = string.Empty, TechStack = string.Empty
                };
                plan.NewApplications.Add(appEntity);
                appState = ProjectScanStates.New;
                needsProjectLabel = true;
            }
            else
            {
                appEntity = existingApp;
                appName = existingApp.AppName;
                var values = projectValuesByApp.GetValueOrDefault(existingApp.Id) ?? [];
                if (values.Any(value => !value.Equals(project, StringComparison.OrdinalIgnoreCase)))
                {
                    appState = ProjectScanStates.Conflict;
                    appMessage = $"Application code {existingApp.AppCode} already belongs to another project.";
                    hasConflict = true;
                }
                else if (values.Any(value => value.Equals(project, StringComparison.OrdinalIgnoreCase)))
                {
                    appState = ProjectScanStates.Unchanged;
                }
                else
                {
                    appState = ProjectScanStates.Unchanged;
                    needsProjectLabel = true;
                }
            }

            appByServiceName[serviceName] = appEntity;
            appStateByServiceName[serviceName] = appState;

            if (needsProjectLabel && appState != ProjectScanStates.Conflict)
            {
                EnsureProjectLabel();
                plan.NewApplicationLabels.Add(new ApplicationLabel
                {
                    OwnerUserId = actor, ApplicationId = appEntity.Id, LabelId = projectLabel!.Id
                });
            }

            answer.Applications.Add(new ProjectScanApplicationResultDto
            {
                AppCode = appCode, AppName = appName, State = appState, Message = appMessage
            });

            foreach (var port in service.Ports ?? [])
            {
                var protocol = port.Protocol!.Trim().ToUpperInvariant();
                var kind = port.Kind!.Trim().ToUpperInvariant();
                var number = port.Number;
                existingPortsByNumber.TryGetValue(number, out var existingPort);

                string portState;
                string? message = null;
                Guid? portMappingId;
                var answerProtocol = protocol;
                var answerProbeEnabled = port.Probe;
                PortMapping? newPort = null;

                if (existingPort is not null)
                {
                    answerProtocol = existingPort.Protocol.Trim().ToUpperInvariant();
                    answerProbeEnabled = existingPort.ProbeEnabled;
                    portMappingId = existingPort.Id;
                    if (existingApp is not null && existingPort.AppId == existingApp.Id)
                    {
                        if (existingPort.Protocol.Trim().Equals(protocol, StringComparison.OrdinalIgnoreCase))
                        {
                            portState = ProjectScanStates.Unchanged;
                        }
                        else
                        {
                            portState = ProjectScanStates.Conflict;
                            message = $"Port {number} of application {existingApp.AppCode} is stored with protocol {existingPort.Protocol}.";
                            hasConflict = true;
                        }
                    }
                    else
                    {
                        portState = ProjectScanStates.Conflict;
                        var holder = appsById.GetValueOrDefault(existingPort.AppId);
                        message = holder is null
                            ? $"Port {number} is already assigned to another application."
                            : $"Port {number} is already assigned to {holder.AppCode.Trim()}.";
                        hasConflict = true;
                    }
                }
                else if ((portsByNumber.GetValueOrDefault(number) ?? []).Count > 1)
                {
                    portState = ProjectScanStates.Conflict;
                    message = $"Port {number} is listed by more than one service ({string.Join(", ", portsByNumber[number])}).";
                    hasConflict = true;
                    portMappingId = null;
                }
                else
                {
                    portState = ProjectScanStates.New;
                    newPort = new PortMapping
                    {
                        Id = Guid.NewGuid(), OwnerUserId = actor, ServerId = serverEntity.Id, AppId = appEntity.Id,
                        PortNumber = number, Protocol = protocol, ProbeEnabled = port.Probe, ProbeKind = kind,
                        ProbeHttpPath = kind == ProbeKinds.Http ? port.HttpPath : null
                    };
                    plan.NewPorts.Add(newPort);
                    portMappingId = apply ? newPort.Id : null;
                }

                answer.Ports.Add(new ProjectScanPortResultDto
                {
                    PortMappingId = portMappingId, AppCode = appCode, IpAddress = serverEntity.IpAddress,
                    Number = number, Protocol = answerProtocol, State = portState,
                    ProbeEnabled = answerProbeEnabled,
                    ProbeAllowed = _allowList.IsAllowed(serverEntity.IpAddress),
                    Message = message
                });
                portStateByKey[$"{appCode}|{number}"] = new PortPlan(portState, existingPort, newPort);
            }
        }

        var seenDependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in services)
        {
            var serviceName = service!.Name!.Trim();
            var sourceApp = appByServiceName[serviceName];
            var sourceCode = $"{project}-{serviceName}".ToUpperInvariant();
            foreach (var dependency in service.DependsOn ?? [])
            {
                var targetName = dependency.Service!.Trim();
                var destCode = $"{project}-{targetName}".ToUpperInvariant();
                var key = $"{sourceCode}|{destCode}|{dependency.Port}";
                if (!seenDependencies.Add(key)) continue;

                var destApp = appByServiceName[targetName];
                var portPlan = portStateByKey[$"{destCode}|{dependency.Port}"];
                var destPortId = portPlan.Existing?.Id ?? portPlan.New?.Id;
                var existingDependency = destPortId is null
                    ? null
                    : existingDependencies.FirstOrDefault(item =>
                        item.SourceAppId == sourceApp.Id && item.DestAppId == destApp.Id &&
                        item.DestPortId == destPortId && item.ExternalServiceId == null);

                string state;
                string? message = null;
                if (existingDependency is not null)
                {
                    state = ProjectScanStates.Unchanged;
                }
                else if (portPlan.State == ProjectScanStates.Conflict ||
                         appStateByServiceName[serviceName] == ProjectScanStates.Conflict ||
                         appStateByServiceName[targetName] == ProjectScanStates.Conflict)
                {
                    state = ProjectScanStates.Conflict;
                    message = $"The dependency {sourceCode} -> {destCode}:{dependency.Port} touches an item in conflict.";
                    hasConflict = true;
                }
                else
                {
                    state = ProjectScanStates.New;
                    plan.NewDependencies.Add(new AppDependency
                    {
                        Id = Guid.NewGuid(), OwnerUserId = actor, SourceAppId = sourceApp.Id,
                        DestAppId = destApp.Id, DestPortId = destPortId!.Value,
                        ExternalServiceId = null, ConnectionType = "Automatic", CreatedAt = now
                    });
                }

                answer.Dependencies.Add(new ProjectScanDependencyResultDto
                {
                    SourceAppCode = sourceCode, DestAppCode = destCode, Port = dependency.Port,
                    State = state, Message = message
                });
            }
        }

        if (server is not null)
        {
            var scannedPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var service in services)
            {
                var serviceName = service!.Name!.Trim();
                var appCode = $"{project}-{serviceName}".ToUpperInvariant();
                foreach (var port in service.Ports ?? [])
                    scannedPairs.Add($"{appCode}|{port.Number}");
            }

            var projectAppIds = ownerApps
                .Where(app => (projectValuesByApp.GetValueOrDefault(app.Id) ?? [])
                    .Any(value => value.Equals(project, StringComparison.OrdinalIgnoreCase)))
                .Select(app => app.Id)
                .ToHashSet();
            foreach (var port in existingPorts.Where(port => projectAppIds.Contains(port.AppId)))
            {
                var storedApp = appsById[port.AppId];
                var pair = $"{storedApp.AppCode.Trim().ToUpperInvariant()}|{port.PortNumber}";
                if (scannedPairs.Contains(pair)) continue;
                answer.Missing.Add(new ProjectScanMissingPortDto
                {
                    AppCode = storedApp.AppCode, IpAddress = server.IpAddress, Number = port.PortNumber
                });
            }
        }

        answer.CanApply = !hasConflict;
        plan.Answer = answer;
        return plan;
    }

    private async Task PersistAsync(
        string actor, ScanPlan plan, OwnerCatalogState ownerState, CancellationToken cancellationToken)
    {
        await _ownerLabels.EnsureAsync(actor, cancellationToken);

        if (plan.NewServer is not null || plan.NewApplications.Count > 0 || plan.NewProjectLabel is not null)
        {
            if (plan.NewServer is not null) _context.Servers.Add(plan.NewServer);
            if (plan.NewApplications.Count > 0) _context.Applications.AddRange(plan.NewApplications);
            if (plan.NewProjectLabel is not null) _context.Labels.Add(plan.NewProjectLabel);
            await _context.SaveChangesAsync(cancellationToken);
        }

        if (plan.NewApplicationLabels.Count > 0 || plan.NewPorts.Count > 0)
        {
            if (plan.NewApplicationLabels.Count > 0) _context.ApplicationLabels.AddRange(plan.NewApplicationLabels);
            if (plan.NewPorts.Count > 0) _context.PortMappings.AddRange(plan.NewPorts);
            await _context.SaveChangesAsync(cancellationToken);
        }

        if (plan.NewDependencies.Count > 0)
        {
            _context.AppDependencies.AddRange(plan.NewDependencies);
            ownerState.TopologyVersion++;
            ownerState.UpdatedAt = _timeProvider.GetUtcNow().UtcDateTime;
            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<OwnerCatalogState> LockOwnerStateAsync(string ownerUserId, CancellationToken cancellationToken)
    {
        if (_context.Database.IsRelational())
        {
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO owner_catalog_states (owner_user_id, topology_version, updated_at) VALUES ({ownerUserId}, 0, CURRENT_TIMESTAMP) ON CONFLICT (owner_user_id) DO NOTHING",
                cancellationToken);
            return await _context.OwnerCatalogStates.FromSqlInterpolated(
                    $"SELECT * FROM owner_catalog_states WHERE owner_user_id = {ownerUserId} FOR UPDATE")
                .SingleAsync(cancellationToken);
        }

        var state = await _context.OwnerCatalogStates.SingleOrDefaultAsync(
            item => item.OwnerUserId == ownerUserId, cancellationToken);
        if (state is not null) return state;
        state = new OwnerCatalogState { OwnerUserId = ownerUserId };
        _context.OwnerCatalogStates.Add(state);
        return state;
    }

    private sealed class ScanPlan
    {
        public ProjectScanAnswerDto? Answer { get; set; }
        public string? Error { get; set; }
        public Server? NewServer { get; set; }
        public Label? NewProjectLabel { get; set; }
        public List<AppEntity> NewApplications { get; } = [];
        public List<ApplicationLabel> NewApplicationLabels { get; } = [];
        public List<PortMapping> NewPorts { get; } = [];
        public List<AppDependency> NewDependencies { get; } = [];

        public static ScanPlan FromError(string message) => new() { Error = message };
    }

    private sealed record AppLabelLink(Guid ApplicationId, Guid LabelId);

    private sealed record PortPlan(string State, PortMapping? Existing, PortMapping? New);

    private sealed record ApplyOutcome(ProjectScanResult? Result, ProjectScanAnswerDto? Answer, bool Retry)
    {
        public static ApplyOutcome Done(ProjectScanResult result) => new(result, null, false);

        public static ApplyOutcome RetryWith(ProjectScanAnswerDto answer) => new(null, answer, true);
    }
}
