namespace AuditNode.Application.DTOs;

/// <summary>
/// General figures of the installation for the Overview page of the administration console.
/// Only counts are carried: no name, address, label or identifier of the rows counted.
/// </summary>
public sealed record AdminOverviewDto(
    AdminOverviewUsersDto Users,
    AdminOverviewCatalogDto Catalog,
    AdminOverviewPortsDto Ports,
    DateTimeOffset GeneratedAt);

/// <summary>
/// Account figures. <see cref="Administrators"/> counts the holders of the SystemAdmin role,
/// locked ones included; <see cref="Locked"/> counts the accounts disabled by an administrator.
/// </summary>
public sealed record AdminOverviewUsersDto(int Total, int Administrators, int Locked);

/// <summary>Catalog figures over every owner.</summary>
public sealed record AdminOverviewCatalogDto(
    int Datacenters,
    int Servers,
    int Applications,
    int ExternalServices,
    int Dependencies);

/// <summary>
/// Port figures over every owner. <see cref="Monitored"/> counts the ports whose monitoring is
/// switched on; <see cref="Up"/>, <see cref="Down"/> and <see cref="Unknown"/> split exactly
/// those, and a monitored port without a result yet counts as unknown.
/// </summary>
public sealed record AdminOverviewPortsDto(
    int Total,
    int Monitored,
    int Up,
    int Down,
    int Unknown);
