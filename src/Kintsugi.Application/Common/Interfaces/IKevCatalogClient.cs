using System.Globalization;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Vulnerabilities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// Fetches CISA's Known Exploited Vulnerabilities catalog — the list of CVEs observed being
/// exploited in the wild.
/// </summary>
/// <remarks>
/// <para>
/// One anonymous GET of a single JSON document (roughly 1.7 MB, ~1700 entries, refreshed most
/// weekdays), so there is no paging, no key and no rate limit to respect. That makes it the cheap
/// half of this feature and the half worth running first: it needs no CPE mapping at all.
/// </para>
/// <para>
/// <b>A KEV entry cannot tell you whether you are affected.</b> Each carries a CVE id, a vendor, a
/// product and a due date. It establishes list membership. Product and version evidence
/// from NVD, Microsoft or a distribution advisory establishes device applicability.
/// </para>
/// </remarks>
public interface IKevCatalogClient
{
    /// <summary>
    /// Downloads the current catalog. Throws on any failure — a caller must not treat "the fetch
    /// failed" as "the catalog is empty", because the difference decides whether a CVE's exploited
    /// flag is withdrawn or left standing.
    /// </summary>
    Task<KevCatalog> GetCatalogAsync(CancellationToken cancellationToken);
}

/// <param name="CatalogVersion">CISA's own version stamp, e.g. <c>2026.09.09</c>. Reported to the
/// settings screen so an administrator can see how fresh what they are looking at is.</param>
public record KevCatalog(string? CatalogVersion, DateTimeOffset? ReleasedUtc, IReadOnlyList<KevEntry> Entries)
{
    // CISA versions are dates, sometimes with a same-day revision. Numeric ordering matters
    // for revisions 2 and 10. The stored version is the last accepted release, while the
    // refresh timestamp is our download time and cannot establish the order of two releases.
    private static Version ReadVersion(string? value)
    {
        if (!string.IsNullOrEmpty(value) && value.Length is >= 10 and <= 32
            && DateOnly.TryParseExact(value[..10], "yyyy.MM.dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date)
            && (value.Length == 10 || value[10] == '.' && value[11..].All(char.IsAsciiDigit))
            && Version.TryParse(value, out var version))
        {
            return new Version(date.Year, date.Month, date.Day, Math.Max(0, version.Revision));
        }

        throw new ExternalServiceException("Missing or invalid CISA KEV catalog version.");
    }

    /// <summary>Validate the complete list before the caller changes any tracked rows.</summary>
    public HashSet<string> Validate(string? previousVersion = null, IReadOnlyCollection<string>? previousIds = null)
    {
        var version = ReadVersion(CatalogVersion);
        // A future version would make every subsequent legitimate release look like a rollback.
        if (ReleasedUtc is null || Entries is not { Count: > 0 }
            || ReleasedUtc > DateTimeOffset.UtcNow.AddMinutes(5)
            || ReleasedUtc.Value.UtcDateTime.Date < new DateTime(version.Major, version.Minor, version.Build))
            throw new ExternalServiceException("Missing entries or inconsistent CISA KEV release date.");

        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Entries)
        {
            // The wire adapter normalises casing and whitespace before this check. Reject the
            // entire list if even one identifier would be dropped or collide in the database.
            if (entry?.CveId is not { Length: <= 32 } id || !id.All(char.IsAscii)
                || id != id.Trim().ToUpperInvariant() || !CveId.IsValid(id) || !listed.Add(id))
                throw new ExternalServiceException("Missing, invalid or duplicate CISA KEV identifier.");
        }

        var previous = previousVersion is null ? null : ReadVersion(previousVersion);
        if (previous is not null && version < previous)
            throw new ExternalServiceException("CISA returned an older KEV catalog.");

        if (previousIds is { Count: > 0 })
        {
            // Additions can hide a truncated response if we compare only the two totals. Allow
            // individual withdrawals on new releases, but hold a loss of more than 1% for review.
            var removed = previousIds.Count(id => !listed.Contains(id));
            if (removed > Math.Max(1, previousIds.Count / 100) || removed == previousIds.Count
                || (removed > 0 && version == previous))
                throw new ExternalServiceException("The CISA KEV catalog appears incomplete. Keeping the previous listings.");
        }

        return listed;
    }
}

/// <param name="KnownRansomwareUse">CISA records this as the string "Known" or "Unknown"; it is
/// parsed to a bool here so no consumer has to know that.</param>
public record KevEntry(
    string CveId,
    string? VendorProject,
    string? Product,
    string? VulnerabilityName,
    DateTimeOffset? DateAddedUtc,
    DateTimeOffset? DueDateUtc,
    bool KnownRansomwareUse,
    string? ShortDescription,
    string? RequiredAction);
