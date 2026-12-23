using Kintsugi.Application.SnipeIt.Commands.SyncSnipeItAssets;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Coverage;

/// <summary>What <see cref="SnipeMatch"/> found for one host.</summary>
public sealed record SnipeMatchResult(string State, SnipeItAssetSnapshot? Asset);

/// <summary>
/// A host's Snipe-IT asset by serial (IP-1320), pure. Only a serial that passes <see cref="SnipeItSync.IsUsableSerial"/> is
/// matched. One live asset is that asset; two or more live ones are <see cref="Duplicate"/> (Snipe has the PC twice); with no
/// live asset, an archived one stands, the newest id if there are several. See "Coverage: CrowdStrike and Snipe-IT against
/// Kintsugi" in src/CLAUDE.md.
/// </summary>
public static class SnipeMatch
{
    public const string Matched = "matched";
    public const string NotInSnipe = "notInSnipe";
    public const string Duplicate = "duplicate";
    public const string UnmatchableSerial = "unmatchableSerial";

    /// <summary>Why a deployed Snipe-IT asset with no usable serial is listed: it can match no host, so the record needs fixing.</summary>
    public const string UnusableSerialReason = "Serial missing or a placeholder in Snipe-IT";

    public static ILookup<string, SnipeItAssetSnapshot> Index(IEnumerable<SnipeItAssetSnapshot> assets) =>
        assets.Where(a => !string.IsNullOrEmpty(a.Serial)).ToLookup(a => SnipeItSync.Key(a.Serial), StringComparer.Ordinal);

    public static SnipeMatchResult Of(string? serial, ILookup<string, SnipeItAssetSnapshot> index)
    {
        if (string.IsNullOrWhiteSpace(serial) || !SnipeItSync.IsUsableSerial(serial))
        {
            return new SnipeMatchResult(UnmatchableSerial, null);
        }

        var found = index[SnipeItSync.Key(serial)].ToList();
        var live = found.Where(a => !a.Archived).ToList();
        if (live.Count == 1)
        {
            return new SnipeMatchResult(Matched, live[0]);
        }

        if (live.Count > 1)
        {
            return new SnipeMatchResult(Duplicate, null);
        }

        return found.Count > 0
            ? new SnipeMatchResult(Matched, found.OrderByDescending(a => a.AssetId).First())
            : new SnipeMatchResult(NotInSnipe, null);
    }

    /// <summary>Whether Snipe says the asset is finished with: archived, or any status type but deployable. The rule of
    /// <c>SnipeItRunReport.StatusHosts</c>.</summary>
    public static bool IsRetired(SnipeItAssetSnapshot asset) => asset.Archived || asset.StatusType is not (null or "deployable");

    /// <summary>The asset's page, from the saved Snipe-IT address, only when that is https. Built on read, never stored.</summary>
    public static string? LinkFor(string? baseUrl, int assetId) =>
        baseUrl is not null && baseUrl.Trim().StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? $"{baseUrl.Trim().TrimEnd('/')}/hardware/{assetId}" : null;
}
