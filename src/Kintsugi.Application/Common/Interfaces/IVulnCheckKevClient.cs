namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// VulnCheck's KEV catalogue: a second list of CVEs exploited in the wild, usually earlier than CISA's and about six times
/// as large. Free for a Community account (a token), with credit to VulnCheck.
/// </summary>
/// <remarks>
/// Everything it returns is text written by someone outside this organisation, so it is stored and shown as plain text and
/// never handed to an AI prompt or a script. The links to public exploit code it carries are deliberately dropped.
/// </remarks>
public interface IVulnCheckKevClient
{
    /// <summary>Whether a token is configured. Without one the refresh skips VulnCheck silently: it is optional.</summary>
    bool IsConfigured { get; }

    /// <summary>Entries VulnCheck added or changed on or after <paramref name="sinceUtc"/>, newest first, cut to
    /// <paramref name="limit"/>. Throws on any failure, so a failed fetch is never read as "nothing new".</summary>
    Task<IReadOnlyList<VulnCheckEntry>> GetRecentAsync(DateTimeOffset sinceUtc, int limit, CancellationToken cancellationToken);
}

/// <param name="Canary">VulnCheck's own honeypots saw it exploited.</param>
public record VulnCheckEntry(
    string CveId, string? VendorProject, string? Product, string? VulnerabilityName, DateTimeOffset AddedUtc,
    string? ShortDescription, bool Canary);
