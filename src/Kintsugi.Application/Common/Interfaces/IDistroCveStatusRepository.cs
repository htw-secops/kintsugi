using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IDistroCveStatusRepository
{
    /// <summary>
    /// CVEs worth asking Ubuntu about: KEV-listed or CVSS 9.0 and over, matched on a package of an
    /// Ubuntu-family host, and not fetched since <paramref name="fetchedBeforeUtc"/>. Never fetched
    /// first, then the least recently fetched; at most <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<string>> GetCvesToFetchAsync(DateTimeOffset fetchedBeforeUtc, int limit, CancellationToken cancellationToken);

    /// <summary>Replaces what is held for the CVE and distribution with this fetch, in one save.
    /// An empty answer is recorded too, so a CVE Ubuntu has no record of is not asked about again
    /// for a day.</summary>
    Task ReplaceAsync(string cveId, string distro, IReadOnlyList<DistroCveStatus> rows, CancellationToken cancellationToken);

    Task<IReadOnlyList<DistroCveStatus>> GetAsync(IReadOnlyCollection<string> cveIds, string distro, CancellationToken cancellationToken);

    /// <summary>
    /// These hosts' KEV-listed or critical (CVSS 9.0 and over) findings on their Linux packages, read
    /// from the stored OSV matches. <paramref name="ecosystems"/> are the OSV ecosystems the hosts'
    /// packages may be assessed under; the caller keeps the rows that fit each host.
    /// </summary>
    Task<IReadOnlyList<HostPackageFinding>> GetHostPackageFindingsAsync(
        IReadOnlyCollection<Guid> hostIds, IReadOnlyCollection<string> ecosystems, CancellationToken cancellationToken);
}

/// <param name="Archive">The Ubuntu archive the installed version was verified against, for a
/// derivative such as Pop!_OS; null on Ubuntu itself.</param>
public record HostPackageFinding(
    Guid HostId, string CveId, string Ecosystem, string SourcePackage, string Version, string? Archive, bool KnownExploited, double? CvssBaseScore);
