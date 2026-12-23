namespace Kintsugi.Domain.Entities;

/// <summary>
/// One Snipe-IT asset as the hourly sync last read it (IP-1320): what the Hosts page's Snipe-IT column and the Autonomy
/// page's Coverage panel say about a host. Written by <c>SyncSnipeItAssetsCommand</c> from the lists it already reads, and
/// replaced whole each run. Keyed by Snipe's own asset id. **No person is stored**: Snipe's <c>assigned_to</c> is reduced to
/// <see cref="CheckedOut"/>. See "Coverage: CrowdStrike and Snipe-IT against Kintsugi" in src/CLAUDE.md.
/// </summary>
public class SnipeItAssetSnapshot
{
    public const int MaxTextLength = 256;

    public int AssetId { get; private set; }

    /// <summary>Upper-cased and trimmed; null when the asset has none.</summary>
    public string? Serial { get; private set; }
    public string? AssetTag { get; private set; }
    public string? ModelName { get; private set; }
    public string? StatusName { get; private set; }

    /// <summary>Snipe's status type: <c>deployable</c>, <c>pending</c>, <c>undeployable</c> or <c>archived</c>.</summary>
    public string? StatusType { get; private set; }
    public bool Archived { get; private set; }
    public int? CategoryId { get; private set; }
    public bool CheckedOut { get; private set; }
    public DateTimeOffset PulledUtc { get; private set; }

    private SnipeItAssetSnapshot()
    {
    }

    public static SnipeItAssetSnapshot Create(
        int assetId, string? serial, string? assetTag, string? modelName, string? statusName, string? statusType, bool archived,
        int? categoryId, bool checkedOut, DateTimeOffset pulledUtc)
    {
        var row = new SnipeItAssetSnapshot { AssetId = assetId };
        row.Replace(serial, assetTag, modelName, statusName, statusType, archived, categoryId, checkedOut, pulledUtc);
        return row;
    }

    public void Replace(
        string? serial, string? assetTag, string? modelName, string? statusName, string? statusType, bool archived, int? categoryId,
        bool checkedOut, DateTimeOffset pulledUtc)
    {
        Serial = string.IsNullOrWhiteSpace(serial) ? null : Fit(serial.Trim().ToUpperInvariant());
        AssetTag = Fit(assetTag);
        ModelName = Fit(modelName);
        StatusName = Fit(statusName);
        StatusType = Fit(statusType)?.ToLowerInvariant();
        Archived = archived;
        CategoryId = categoryId;
        CheckedOut = checkedOut;
        PulledUtc = pulledUtc;
    }

    private static string? Fit(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length > MaxTextLength ? trimmed[..MaxTextLength] : trimmed;
    }
}
