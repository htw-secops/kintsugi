using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class DistroCveStatusRepository : IDistroCveStatusRepository
{
    /// <summary>The row that says "asked, and Ubuntu has nothing". No host release is ever called
    /// this, so readers never match it.</summary>
    internal const string NoRecord = "-";

    private readonly ApplicationDbContext _context;

    public DistroCveStatusRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<string>> GetCvesToFetchAsync(
        DateTimeOffset fetchedBeforeUtc, int limit, CancellationToken cancellationToken)
    {
        var candidates = await (
            from match in _context.PackageVulnerabilityMatches.AsNoTracking()
            join vulnerability in _context.Vulnerabilities.AsNoTracking() on match.VulnerabilityId equals vulnerability.Id
            join assessment in _context.PackageAssessments.AsNoTracking() on match.PackageAssessmentId equals assessment.Id
            // Only what a live host still has installed: an assessment lingers until the next reconcile, and a deleted
            // host's packages are not worth a call to ubuntu.com.
            join package in _context.InstalledPackages.AsNoTracking()
                on new { assessment.Name, assessment.Version } equals new { package.Name, package.Version }
            join host in _context.Hosts.AsNoTracking() on package.HostId equals host.Id
            where host.DeletedAtUtc == null && assessment.Ecosystem.StartsWith("Ubuntu:") &&
                  (vulnerability.KnownExploited || vulnerability.VulnCheckAddedUtc != null || vulnerability.CvssBaseScore >= 9.0)
            select vulnerability.CveId).Distinct().ToListAsync(cancellationToken);
        // Stored statuses are upper-case (DistroCveStatus.Create), so compare like with like.
        candidates = candidates.Select(c => c.ToUpperInvariant()).Distinct().ToList();
        if (candidates.Count == 0) return [];

        var fetched = await _context.DistroCveStatuses.AsNoTracking()
            .Where(s => s.Distro == DistroCveStatus.Ubuntu && candidates.Contains(s.CveId))
            .GroupBy(s => s.CveId)
            .Select(g => new { CveId = g.Key, At = g.Max(s => s.FetchedAtUtc) })
            .ToDictionaryAsync(x => x.CveId, x => x.At, StringComparer.OrdinalIgnoreCase, cancellationToken);

        return candidates
            .Where(c => !fetched.TryGetValue(c, out var at) || at < fetchedBeforeUtc)
            .OrderBy(c => fetched.TryGetValue(c, out var at) ? at : DateTimeOffset.MinValue)
            .ThenBy(c => c, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
    }

    public async Task ReplaceAsync(
        string cveId, string distro, IReadOnlyList<DistroCveStatus> rows, CancellationToken cancellationToken)
    {
        var id = cveId.ToUpperInvariant();
        var existing = await _context.DistroCveStatuses.Where(s => s.CveId == id && s.Distro == distro).ToListAsync(cancellationToken);
        _context.DistroCveStatuses.RemoveRange(existing);
        if (rows.Count == 0)
        {
            rows = [DistroCveStatus.Create(id, distro, NoRecord, NoRecord, "DNE", null, DateTimeOffset.UtcNow)];
        }

        await _context.DistroCveStatuses.AddRangeAsync(rows, cancellationToken);
    }

    public async Task<IReadOnlyList<DistroCveStatus>> GetAsync(
        IReadOnlyCollection<string> cveIds, string distro, CancellationToken cancellationToken)
    {
        if (cveIds.Count == 0) return [];
        var ids = cveIds.Select(c => c.ToUpperInvariant()).Distinct().ToList();
        return await _context.DistroCveStatuses.AsNoTracking()
            .Where(s => s.Distro == distro && s.Release != NoRecord && ids.Contains(s.CveId))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<HostPackageFinding>> GetHostPackageFindingsAsync(
        IReadOnlyCollection<Guid> hostIds, IReadOnlyCollection<string> ecosystems, CancellationToken cancellationToken)
    {
        if (ecosystems.Count == 0 || hostIds.Count == 0) return [];
        return await (
            from package in _context.InstalledPackages.AsNoTracking()
            where hostIds.Contains(package.HostId)
            join assessment in _context.PackageAssessments.AsNoTracking()
                on new { package.Name, package.Version } equals new { assessment.Name, assessment.Version }
            where ecosystems.Contains(assessment.Ecosystem)
            join match in _context.PackageVulnerabilityMatches.AsNoTracking() on assessment.Id equals match.PackageAssessmentId
            join vulnerability in _context.Vulnerabilities.AsNoTracking() on match.VulnerabilityId equals vulnerability.Id
            where vulnerability.KnownExploited || vulnerability.VulnCheckAddedUtc != null || vulnerability.CvssBaseScore >= 9.0
            select new HostPackageFinding(
                package.HostId, vulnerability.CveId, assessment.Ecosystem, package.Name, package.Version, package.UbuntuArchive,
                vulnerability.KnownExploited || vulnerability.VulnCheckAddedUtc != null, vulnerability.CvssBaseScore))
            .Distinct().ToListAsync(cancellationToken);
    }
}
