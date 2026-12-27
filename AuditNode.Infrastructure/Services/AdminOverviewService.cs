using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Constants;
using AuditNode.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AuditNode.Infrastructure.Services;

/// <summary>
/// Counts the installation for the Overview page. Every figure is one aggregate query with the
/// owner filter ignored, so it covers every owner and the number of queries stays the same
/// whatever the amount of data. Nothing on this path changes a row.
/// </summary>
public sealed class AdminOverviewService(AuditDbContext context) : IAdminOverviewService
{
    public async Task<AdminOverviewDto> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        // The enablement flag splits the accounts, so one query gives both the total and the
        // locked count. IsDisabled is the state the Users page shows; LockoutEnd is throttling.
        var userStates = await context.Users.AsNoTracking()
            .GroupBy(user => user.IsDisabled)
            .Select(group => new { Disabled = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        var usersTotal = userStates.Sum(row => row.Count);
        var locked = userStates.Where(row => row.Disabled).Sum(row => row.Count);

        // The holders of the role, whatever the state of the account.
        var administrators = await context.UserRoles.AsNoTracking()
            .CountAsync(
                link => context.Roles.Any(role =>
                    role.Id == link.RoleId && role.Name == IdentityAuthService.SystemAdminRole),
                cancellationToken);

        var datacenters = await context.Datacenters.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(cancellationToken);
        var servers = await context.Servers.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(cancellationToken);
        var applications = await context.Applications.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(cancellationToken);
        var externalServices = await context.ExternalServices.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(cancellationToken);
        var dependencies = await context.AppDependencies.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(cancellationToken);

        // One query for the total and the monitored ports: the monitoring flag splits them.
        var portStates = await context.PortMappings.IgnoreQueryFilters().AsNoTracking()
            .GroupBy(port => port.ProbeEnabled)
            .Select(group => new { Monitored = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        var portsTotal = portStates.Sum(row => row.Count);
        var monitored = portStates.Where(row => row.Monitored).Sum(row => row.Count);

        // The latest result of the monitored ports, grouped by its status in one query.
        var resultStates = await context.PortMappings.IgnoreQueryFilters().AsNoTracking()
            .Where(port => port.ProbeEnabled && port.ProbeResult != null)
            .GroupBy(port => port.ProbeResult!.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        var up = resultStates.Where(row => row.Status == ProbeStatuses.Up).Sum(row => row.Count);
        var down = resultStates.Where(row => row.Status == ProbeStatuses.Down).Sum(row => row.Count);
        // Every monitored port is up, down or without a usable result, so the remainder is
        // unknown and the three figures always add up to the monitored ports.
        var unknown = monitored - up - down;

        return new AdminOverviewDto(
            new AdminOverviewUsersDto(usersTotal, administrators, locked),
            new AdminOverviewCatalogDto(datacenters, servers, applications, externalServices, dependencies),
            new AdminOverviewPortsDto(portsTotal, monitored, up, down, unknown),
            DateTimeOffset.UtcNow);
    }
}
