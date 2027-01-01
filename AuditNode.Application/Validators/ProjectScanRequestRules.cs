using AuditNode.Application.DTOs;
using AuditNode.Domain.Constants;

namespace AuditNode.Application.Validators;

/// <summary>
/// Shape and limit rules of a project scan. All of them are checked before any database read,
/// using the same field limits and probe rules the catalog validators apply.
/// </summary>
public static class ProjectScanRequestRules
{
    /// <summary>Services, ports and dependencies together may not exceed this count.</summary>
    public const int MaxRows = 5_000;

    public const int MaxProtocolLength = 20;
    public const int MaxHttpPathLength = 500;

    public static string? Validate(ProjectScanRequestDto? request)
    {
        if (request is null) return "A scan request is required.";
        if (request.Server is null) return "The scan must name a server.";

        var services = request.Services ?? [];
        var totalRows = services.Count
            + services.Sum(service => service?.Ports?.Count ?? 0)
            + services.Sum(service => service?.DependsOn?.Count ?? 0);
        if (totalRows > MaxRows)
            return $"The scan has {totalRows} rows; a scan accepts at most {MaxRows} rows.";

        var project = request.Project?.Trim() ?? string.Empty;
        if (project.Length == 0) return "The scan must name a project.";
        if (project.Length > FieldLimits.Name) return $"A project name cannot exceed {FieldLimits.Name} characters.";

        var environment = request.Environment?.Trim() ?? string.Empty;
        if (environment.Length == 0) return "The scan must name an environment.";
        if (environment.Length > FieldLimits.State) return $"An environment cannot exceed {FieldLimits.State} characters.";

        var ownerTeam = request.OwnerTeam?.Trim() ?? string.Empty;
        if (ownerTeam.Length == 0) return "The scan must name an owner team.";
        if (ownerTeam.Length > FieldLimits.Team) return $"An owner team cannot exceed {FieldLimits.Team} characters.";

        var hostname = request.Server.Hostname?.Trim() ?? string.Empty;
        if (hostname.Length == 0) return "The scan must name the server hostname.";
        if (hostname.Length > FieldLimits.Name) return $"A hostname cannot exceed {FieldLimits.Name} characters.";

        var ipAddress = request.Server.IpAddress?.Trim() ?? string.Empty;
        if (ipAddress.Length == 0) return "The scan must name the server IP address.";
        if (ipAddress.Length > FieldLimits.IpAddress) return $"An IP address cannot exceed {FieldLimits.IpAddress} characters.";
        if (!CreateServerDtoValidator.BeValidIpv4Address(ipAddress)) return "The server IP must be a valid IPv4 address.";

        var serviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in services)
        {
            if (service is null) return "Every service needs a name.";
            var name = service.Name?.Trim() ?? string.Empty;
            if (name.Length == 0) return "Every service needs a name.";
            if (name.Length > FieldLimits.Name) return $"A service name cannot exceed {FieldLimits.Name} characters.";
            if (!serviceNames.Add(name))
                return $"Service '{name}' appears more than once in the scan.";
            if ($"{project}-{name}".Length > FieldLimits.Short)
                return $"Service '{name}' needs an application code longer than {FieldLimits.Short} characters.";

            var ports = service.Ports ?? [];
            var portNumbers = new HashSet<int>();
            foreach (var port in ports)
            {
                if (port is null) return $"Service '{name}' carries an empty port entry.";
                if (port.Number is < 1 or > 65535)
                    return $"Service '{name}' lists port {port.Number}; a port must be between 1 and 65535.";
                if (!portNumbers.Add(port.Number))
                    return $"Service '{name}' lists port {port.Number} more than once.";

                var protocol = port.Protocol?.Trim() ?? string.Empty;
                if (protocol.Length == 0) return $"Service '{name}' port {port.Number} must name a protocol.";
                if (protocol.Length > MaxProtocolLength)
                    return $"Service '{name}' port {port.Number} protocol cannot exceed {MaxProtocolLength} characters.";

                var kind = port.Kind?.Trim() ?? string.Empty;
                if (!ProbeKinds.All.Any(candidate => candidate.Equals(kind, StringComparison.OrdinalIgnoreCase)))
                    return $"Service '{name}' port {port.Number} has an unknown probe kind.";

                if (port.HttpPath is not null &&
                    (port.HttpPath.Length > MaxHttpPathLength || !port.HttpPath.StartsWith('/')))
                    return $"Service '{name}' port {port.Number} httpPath must start with '/' and stay within {MaxHttpPathLength} characters.";
            }
        }

        var portsByService = services.ToDictionary(
            service => service!.Name!.Trim(),
            service => (service.Ports ?? []).Select(port => port.Number).ToHashSet(),
            StringComparer.OrdinalIgnoreCase);
        foreach (var service in services)
        {
            var name = service!.Name!.Trim();
            foreach (var dependency in service.DependsOn ?? [])
            {
                if (dependency is null) return $"Service '{name}' carries an empty dependsOn entry.";
                var target = dependency.Service?.Trim() ?? string.Empty;
                if (target.Length == 0)
                    return $"Service '{name}' has a dependsOn entry without a service name.";
                if (name.Equals(target, StringComparison.OrdinalIgnoreCase))
                    return $"Service '{name}' cannot depend on itself.";
                if (!serviceNames.Contains(target))
                    return $"Service '{name}' depends on '{target}', which is not in the scan.";
                if (!portsByService[target].Contains(dependency.Port))
                    return $"Service '{name}' depends on '{target}' port {dependency.Port}, which '{target}' does not list.";
            }
        }

        return null;
    }
}
