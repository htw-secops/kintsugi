using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// A cache of "which CVEs does this OSV record stand for", so the same advisory is not fetched
/// again on every run.
/// </summary>
/// <remarks>
/// <para>
/// OSV's batch query answers with identifiers and modification times. Some carry the CVE in the
/// name — <c>UBUNTU-CVE-2024-2511</c>, <c>DEBIAN-CVE-2023-5678</c>, <c>ALPINE-CVE-2024-4603</c> —
/// and those need no lookup. The RHEL family's do not: <c>RLSA-2022:7288</c> is one advisory
/// standing for <c>CVE-2022-3602</c> and <c>CVE-2022-3786</c>, and the only way to learn that is
/// <c>GET /v1/vulns/{id}</c>.
/// </para>
/// <para>
/// An advisory can change after publication. The assessment refreshes stale mappings in place.
/// <see cref="CveIds"/> is a space-separated list rather than a child table on purpose:
/// this is a memo of somebody else's fact, read as a unit and never queried into, and the
/// <see cref="Vulnerability"/> rows it resolves to are the relational half.
/// </para>
/// </remarks>
public class OsvAdvisory : BaseEntity
{
    /// <summary>OSV's own identifier, e.g. <c>RLSA-2022:7288</c>. Unique.</summary>
    public string OsvId { get; private set; } = default!;

    /// <summary>All CVEs mentioned by the advisory. A multi-CVE notice alone does not identify
    /// which CVEs affect a particular package. Older cache entries may also be empty.</summary>
    public string CveIds { get; private set; } = string.Empty;

    /// <summary>The CVSS vector this advisory carries, when it carries one. Cached beside the CVE
    /// ids because it arrives in the same fetch, and because it is what a base score is derived
    /// from when NVD has published none — see <c>CvssVector</c>.</summary>
    public string? CvssVector { get; private set; }

    private OsvAdvisory()
    {
    }

    public static OsvAdvisory Create(string osvId, IEnumerable<string> cveIds, string? cvssVector = null)
    {
        if (string.IsNullOrWhiteSpace(osvId))
        {
            throw new DomainException("An OSV advisory needs an identifier.");
        }

        return new OsvAdvisory
        {
            OsvId = osvId.Trim(),
            CveIds = string.Join(' ', Normalize(cveIds)),
            CvssVector = string.IsNullOrWhiteSpace(cvssVector) ? null : cvssVector.Trim()
        };
    }

    public void Update(IEnumerable<string> cveIds, string? cvssVector = null)
    {
        CveIds = string.Join(' ', Normalize(cveIds));
        CvssVector = string.IsNullOrWhiteSpace(cvssVector) ? null : cvssVector.Trim();
        MarkUpdated();
    }

    public IReadOnlyList<string> Cves =>
        CveIds.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Older writers also stored missing answers. A recent empty or malformed row
    /// has no more authority to clear a finding than a cache miss.</summary>
    public bool CanReuse(DateTimeOffset? modifiedUtc, DateTimeOffset now)
    {
        var checkedUtc = UpdatedAtUtc ?? CreatedAtUtc;
        // Without OSV's revision timestamp allow only a short fallback. Even with one,
        // periodically revalidate in case an upstream correction retained the old timestamp.
        var lifetime = TimeSpan.FromDays(modifiedUtc is null ? 1 : 7);
        return checkedUtc <= now && now - checkedUtc < lifetime
            && (modifiedUtc is null || checkedUtc >= modifiedUtc)
            && Cves is { Count: > 0 } ids && ids.All(IsCveId);
    }

    public static bool IsCveId(string? id) =>
        id is { Length: >= 13 and <= 32 } && id.StartsWith("CVE-", StringComparison.OrdinalIgnoreCase)
        && id[8] == '-' && id[4..8].All(char.IsAsciiDigit) && id[9..].All(char.IsAsciiDigit);

    /// <summary>Only these distribution conventions identify a single CVE directly. An
    /// arbitrary advisory ending in a CVE number still needs a lookup.</summary>
    public static string? CveFromIdentifier(string? osvId)
    {
        if (string.IsNullOrWhiteSpace(osvId)) return null;
        var id = osvId.Trim();
        if (DistributionPrefix(id) is { } prefix) id = id[prefix.Length..];
        return IsCveId(id) ? id.ToUpperInvariant() : null;
    }

    private static string? DistributionPrefix(string id) =>
        id.StartsWith("UBUNTU-CVE-", StringComparison.OrdinalIgnoreCase) ? "Ubuntu-" :
        id.StartsWith("DEBIAN-CVE-", StringComparison.OrdinalIgnoreCase) ? "Debian-" :
        id.StartsWith("ALPINE-CVE-", StringComparison.OrdinalIgnoreCase) ? "Alpine-" : null;

    public static bool IsValidIdentifier(string? id, string? ecosystem = null)
    {
        // The cache key is limited to 128 characters. Refuse malformed keys here so one
        // bad record cannot roll back the unrelated packages sharing its batch.
        if (id is not { Length: > 0 and <= 128 } || !char.IsAsciiLetterOrDigit(id[0])
            || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.' or '+'))
            return false;

        if (id.StartsWith("CVE-", StringComparison.OrdinalIgnoreCase)) return IsCveId(id);
        if (DistributionPrefix(id) is { } prefix)
            return IsCveId(id[prefix.Length..]) && (ecosystem is null
                || ecosystem.StartsWith(prefix[..^1] + ":", StringComparison.OrdinalIgnoreCase));

        return true;
    }

    private static IEnumerable<string> Normalize(IEnumerable<string> cveIds) =>
        cveIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.Ordinal);
}
