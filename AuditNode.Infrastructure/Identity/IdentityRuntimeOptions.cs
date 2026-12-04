namespace AuditNode.Infrastructure.Identity;

/// <summary>
/// Auth settings for locally issued tokens. Bound from the <c>Identity</c>
/// configuration section and validated at startup, so a deployment cannot run with
/// a missing or too-short signing key.
/// </summary>
public sealed class IdentityRuntimeOptions
{
    /// <summary>HMAC-SHA256 needs at least 32 bytes to be a sound key.</summary>
    public const int MinimumSigningKeyBytes = 32;

    public string Issuer { get; set; } = "AuditNode";
    public string Audience { get; set; } = "auditnode-api";
    public string? SigningKey { get; set; }

    public bool IsValid() =>
        !string.IsNullOrWhiteSpace(Issuer)
        && !string.IsNullOrWhiteSpace(Audience)
        && IsAcceptableSigningKey(SigningKey);

    /// <summary>
    /// Rejects keys that look like a placeholder rather than a secret.
    ///
    /// The template ships <c>replace-with-a-random-secret-of-at-least-32-bytes</c>, which passes a
    /// length check while protecting nothing: every deployment that copied the template would
    /// share the same signing key, so anyone could mint a valid token. The same applies to a key
    /// made of one repeated character, which is what a lazy "generate something long" step
    /// produces. Length alone cannot tell a real secret from either of these.
    /// </summary>
    public static bool IsAcceptableSigningKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        if (System.Text.Encoding.UTF8.GetByteCount(key) < MinimumSigningKeyBytes) return false;

        // A placeholder marker anywhere in the key means it was never replaced.
        if (key.Contains("replace", StringComparison.OrdinalIgnoreCase)) return false;

        // One distinct character repeated is not a secret, whatever its length.
        if (key.Distinct().Count() == 1) return false;

        return true;
    }
}
