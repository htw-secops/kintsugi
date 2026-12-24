namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// Reads Ubuntu's own verdict on a CVE from <c>https://ubuntu.com/security/cves/&lt;id&gt;.json</c> (IP-1341).
/// </summary>
/// <remarks>
/// OSV, which <see cref="IOsvClient"/> reads, lists the CVEs Ubuntu has published a fix for. It says
/// nothing about the ones Ubuntu has decided not to fix (<c>ignored</c>, <c>deferred</c>), and
/// those are exactly the findings an administrator mistakes for a failed patch run. The CVE id is
/// the only thing sent: no host, package list or version leaves the server.
/// </remarks>
public interface IUbuntuCveClient
{
    /// <summary>Every (source package, release) status Ubuntu lists for the CVE. An empty list
    /// means Ubuntu has no record of it; a failure throws.</summary>
    Task<IReadOnlyList<UbuntuCveStatus>> GetAsync(string cveId, CancellationToken cancellationToken);
}

/// <param name="FixedVersion">Ubuntu's <c>description</c> field, which is the fixed version only when
/// <paramref name="Status"/> is <c>released</c>; null otherwise.</param>
/// <param name="Pocket">The archive pocket (<c>security</c>, <c>esm-infra</c>…), when Ubuntu names one.</param>
public record UbuntuCveStatus(string SourcePackage, string Release, string Status, string? FixedVersion, string? Pocket = null);

/// <summary>ubuntu.com answered 429: it is asking for fewer requests. The pass stops and the rest waits for the next one.</summary>
public class UbuntuRateLimitedException() : Exception("ubuntu.com asked for fewer requests (HTTP 429).");
