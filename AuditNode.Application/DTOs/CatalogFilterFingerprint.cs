using System.Security.Cryptography;
using System.Text;

namespace AuditNode.Application.DTOs;

public static class CatalogFilterFingerprint
{
    public static string None { get; } = Hash("none");

    public static string Resources(string? ownerUserId, string? labelKey = null, string? labelValue = null, IReadOnlyCollection<Guid>? labelIds = null) =>
        Hash($"ownerUserId={NormalizeExact(ownerUserId)}\nlabelKey={NormalizeExact(labelKey)}\nlabelValue={NormalizeExact(labelValue)}{LabelIds(labelIds)}");

    public static string Applications(string? labelKey, string? labelValue) =>
        Resources(null, labelKey, labelValue);

    public static string Search(string keyword, string? ownerUserId = null, string? labelKey = null, string? labelValue = null, IReadOnlyCollection<Guid>? labelIds = null) =>
        Hash($"q={NormalizeSearch(keyword)}\nownerUserId={NormalizeExact(ownerUserId)}\nlabelKey={NormalizeExact(labelKey)}\nlabelValue={NormalizeExact(labelValue)}{LabelIds(labelIds)}");

    /// <summary>
    /// A request without labelIds carries no labelIds segment, so its fingerprint is the one it had
    /// before the filter existed and cursors already handed out stay valid. With ids, the order and
    /// the repetition of the values do not change the fingerprint.
    /// </summary>
    private static string LabelIds(IReadOnlyCollection<Guid>? labelIds) =>
        labelIds is null || labelIds.Count == 0
            ? string.Empty
            : $"\nlabelIds={string.Join(',', labelIds.Distinct().OrderBy(id => id).Select(id => id.ToString("D")))}";

    private static string NormalizeExact(string? value) => value?.Trim() ?? string.Empty;
    private static string NormalizeSearch(string? value) => value?.Trim().ToLowerInvariant() ?? string.Empty;
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
