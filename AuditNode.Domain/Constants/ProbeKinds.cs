namespace AuditNode.Domain.Constants;

/// <summary>
/// How a port is checked. Stored as a short token so the database and SQL reports stay
/// readable; the two values below are the closed set the model accepts.
/// </summary>
public static class ProbeKinds
{
    /// <summary>Open a TCP connection and close it again.</summary>
    public const string Tcp = "TCP";

    /// <summary>Send a GET to the configured path and read the status code.</summary>
    public const string Http = "HTTP";

    public static readonly IReadOnlyList<string> All = [Tcp, Http];
}
