using System.Net;
using NetNetwork = System.Net.IPNetwork;

namespace AuditNode.Infrastructure.Runtime;

/// <summary>
/// Decides whether a target address falls inside <see cref="RuntimeProbeOptions.AllowedRanges"/>.
/// An empty list allows no address at all, so probing stays off until an administrator names the
/// ranges the API may contact.
/// </summary>
public sealed class ProbeAddressAllowList
{
    private readonly List<IPAddress> _addresses = [];
    private readonly List<NetNetwork> _networks = [];

    public ProbeAddressAllowList(RuntimeProbeOptions options)
    {
        foreach (var entry in options.AllowedRanges ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;

            if (entry.Contains('/', StringComparison.Ordinal))
            {
                if (NetNetwork.TryParse(entry, out var network)) _networks.Add(network);
            }
            else if (IPAddress.TryParse(entry, out var address))
            {
                _addresses.Add(address);
            }
        }
    }

    /// <summary>False when no range is configured.</summary>
    public bool IsEnabled => _addresses.Count > 0 || _networks.Count > 0;

    public bool IsAllowed(string host) =>
        IPAddress.TryParse(host, out var address) && IsAllowed(address);

    public bool IsAllowed(IPAddress address) =>
        _addresses.Any(allowed => allowed.Equals(address)) ||
        _networks.Any(network => network.Contains(address));
}
