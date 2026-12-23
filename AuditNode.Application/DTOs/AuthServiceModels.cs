namespace AuditNode.Application.DTOs;

public sealed record IdentityTokenSet(
    string AccessToken,
    string RefreshToken,
    int ExpiresIn,
    int RefreshExpiresIn);

public sealed class IdentityAuthenticationException : Exception
{
    public IdentityAuthenticationException() : base("Authentication failed.") { }
}

/// <summary>
/// Why a change to an identity was refused. A refusal reports its reason as a stable code next to
/// the sentence, so a client can tell the cases apart without reading the text.
/// </summary>
public enum IdentityConflictReason
{
    IdentityExists = 0,
    SelfAction = 1,
    LastAdmin = 2,
    OwnsCatalog = 3,
}

public sealed class IdentityConflictException : Exception
{
    public IdentityConflictException() : this(IdentityConflictReason.IdentityExists) { }

    public IdentityConflictException(IdentityConflictReason reason) : base(MessageFor(reason))
    {
        Reason = reason;
    }

    public IdentityConflictReason Reason { get; }

    private static string MessageFor(IdentityConflictReason reason) => reason switch
    {
        IdentityConflictReason.SelfAction => "An administrator cannot lock, demote or delete the own account.",
        IdentityConflictReason.LastAdmin => "The last enabled SystemAdmin cannot be changed.",
        IdentityConflictReason.OwnsCatalog => "The identity still owns catalog data.",
        _ => "The identity already exists.",
    };
}

public sealed class IdentityConfigurationException : Exception
{
    public IdentityConfigurationException() : base("Identity service configuration is invalid.") { }

    /// <summary>Carries an operator-facing explanation, e.g. which setting to change.</summary>
    public IdentityConfigurationException(string message) : base(message) { }
}

/// <summary>
/// The request reached the identity layer but the data itself was refused — a weak password, a
/// malformed username, a duplicate email. Distinct from an authentication failure, which is
/// about credentials not matching, and from a conflict on an existing row.
///
/// The field map matters: answering "invalid request" without saying which field is wrong forces
/// the client to guess, so the map is carried through to the response body.
/// </summary>
public sealed class IdentityValidationException : Exception
{
    public IdentityValidationException(IReadOnlyDictionary<string, string[]> errors)
        : base("Identity data failed validation.")
    {
        Errors = errors;
    }

    public IReadOnlyDictionary<string, string[]> Errors { get; }
}

public sealed class IdentityUpstreamUnavailableException : Exception
{
    public IdentityUpstreamUnavailableException() : base("Identity service is unavailable.") { }
}

/// <summary>
/// Too many failed attempts for this (address, username) pair. Carries the wait so the response can
/// say when to try again instead of a bare refusal.
/// </summary>
public sealed class IdentityThrottledException : Exception
{
    public IdentityThrottledException(TimeSpan retryAfter)
        : base("Too many failed sign-in attempts.")
    {
        RetryAfter = retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter;
    }

    public TimeSpan RetryAfter { get; }
}

public sealed class IdentityMutationLockUnavailableException : Exception
{
    public IdentityMutationLockUnavailableException() : base("Identity administration is busy.") { }
    public IdentityMutationLockUnavailableException(Exception innerException) : base("Identity administration is busy.", innerException) { }
}

public sealed class IdentityInvariantViolationException : Exception
{
    public IdentityInvariantViolationException() : base("The enabled SystemAdmin invariant could not be verified.") { }

    public IdentityInvariantViolationException(Exception innerException)
        : base("The enabled SystemAdmin invariant could not be verified.", innerException) { }
}

public sealed class IdentityProtectedException : Exception
{
    public IdentityProtectedException() : base("The protected identity cannot be modified through AuditNode.") { }
}
