namespace AuditNode.Infrastructure.Runtime;

/// <summary>
/// Where to probe and how: a host address, a port, one of <see cref="Domain.Constants.ProbeKinds"/>
/// and, for HTTP, the path to request.
/// </summary>
public sealed record ProbeTarget(string Host, int Port, string Kind, string? HttpPath);
