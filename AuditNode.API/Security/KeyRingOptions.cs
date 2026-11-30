namespace AuditNode.API.Security;

/// <summary>
/// Where the Data Protection key ring lives.
///
/// The key ring protects the opaque pagination cursor issued by the catalog endpoints.
/// With the framework default the ring sits inside the container, so a restart mints new
/// keys and every cursor a client already holds fails to decrypt. Persisting to disk lets
/// the ring survive restarts and be shared by every instance that mounts the same volume.
/// </summary>
public sealed class KeyRingOptions
{
    public const string SectionName = "DataProtection";

    /// <summary>
    /// Directory holding the key ring. Must be a mounted volume in a container so it
    /// outlives the process. The default is intentionally a relative path: an absolute
    /// container path such as /var/auditnode/keys fails on a host or CI runner that cannot
    /// create directories under /var.
    /// </summary>
    public string KeysPath { get; set; } = "data-protection-keys";

    /// <summary>
    /// Application name scopes the keys. All instances that must read each other's
    /// payloads have to use the same value.
    /// </summary>
    public string ApplicationName { get; set; } = "AuditNode";

    public bool IsValid() => !string.IsNullOrWhiteSpace(KeysPath) && !string.IsNullOrWhiteSpace(ApplicationName);
}
