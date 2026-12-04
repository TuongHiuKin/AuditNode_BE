namespace AuditNode.Application.DTOs;

/// <summary>
/// Upper bounds for write DTOs.
///
/// The database declares some of these as unconstrained text, so nothing stops a caller posting a
/// megabyte-long hostname: it stores, then breaks rendering and export for everyone. Validating at
/// the edge keeps the schema untouched while refusing values the product cannot use.
///
/// Where a column does declare a maximum, the value here matches it exactly. Where it does not,
/// 255 is applied — long enough for any real value, short enough that abuse is obvious.
/// </summary>
public static class FieldLimits
{
    public const int Name = 255;
    public const int Short = 100;
    public const int State = 50;

    /// <summary>OwnerUserId columns are 100.</summary>
    public const int OwnerId = 100;

    public const int Team = 255;

    /// <summary>An IPv6 address with a zone index still fits well inside this.</summary>
    public const int IpAddress = 64;

    /// <summary>Subresource Integrity, the most common "icon" value, is about 100 characters.</summary>
    public const int Icon = 2048;

    public const int TechStack = 255;

    public const int Password = 256;
    public const int Email = 254;
}
