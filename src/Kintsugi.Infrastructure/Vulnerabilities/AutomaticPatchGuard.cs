using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.Vulnerabilities.Commands.PatchKnownExploited;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>
/// A reporting match is insufficient to trigger enforcement. Require an independently confirmed
/// product mapping, fresh positive version evidence, and an available target beyond the affected
/// range. Read the tables once per scheduling scope and revalidate in the agent's pickup scope.
/// </summary>
public sealed class AutomaticPatchGuard(ApplicationDbContext db, IUpgradePathRepository paths,
    IKevExposureRepository exposures, TimeProvider time) : IAutomaticPatchGuard
{
    private sealed record Proof(Guid Mapping, CpeSubjectKind Kind, string Subject, string Version, string Cve,
        DateTimeOffset? Checked, string? UpperBound, bool Cisa, DateTimeOffset? VulnCheck, double? Score,
        DateTimeOffset? Published);

    private Dictionary<Guid, SoftwareInventoryReceipt>? _receipts;
    private ILookup<(CpeSubjectKind, string, string), Proof>? _proofs;
    private KevReading? _reading;
    private ILookup<(Guid HostId, string Cve), KevDetection>? _detections;
    private DateTimeOffset? _catalogue;
    private TimeSpan _assessmentAge;

    public Task<string?> ApproveAsync(Host host, string name, string platform, string requester,
        InstallationPatchStatus? installation, string? expectedCve, CancellationToken cancellationToken) =>
        VerifyAsync(host, name, platform, requester, installation, expectedCve, null, cancellationToken);

    public async Task<bool> HasVerifiedFixAsync(Host host, string name, string platform,
        InstallationPatchStatus? installation, string cve, KevReading reading, CancellationToken cancellationToken) =>
        await VerifyAsync(host, name, platform, IAutomaticPatchGuard.ManualKevRequester,
            installation, cve, reading, cancellationToken) == cve;

    private async Task<string?> VerifyAsync(Host host, string name, string platform, string requester,
        InstallationPatchStatus? installation, string? expectedCve, KevReading? plan, CancellationToken cancellationToken)
    {
        if (host.DeletedAtUtc != null || !ForcedRunRules.IsReachable(host, time.GetUtcNow())) return null;
        if (ForcedRunRules.IsServer(host) &&
            (requester != IAutomaticPatchGuard.ManualKevRequester || expectedCve == null)) return null;
        var pickup = expectedCve != null && plan == null;
        if (_receipts == null) await LoadAsync(pickup ? host.Id : null, plan, cancellationToken);
        if (plan != null && _reading?.Refresh.SyncedAtUtc != plan.Refresh.SyncedAtUtc) return null;
        if (_proofs == null || !_receipts!.TryGetValue(host.Id, out var receipt)) return null;
        string key, version;
        string? target;
        DateTimeOffset? reported;
        CpeSubjectKind kind;
        if (name == platform && platform is PlatformBucket.Windows or PlatformBucket.MacOs)
        {
            if (ForcedRunRules.OperatingSystemRunName(host) != name ||
                OperatingSystemSubject.Derive(host) is not { Version: { } installed } os) return null;
            (kind, key, version, target, reported) = (CpeSubjectKind.OperatingSystem, os.SubjectKey, installed,
                host.OperatingSystemLatestVersion, receipt.OperatingSystemUtc);
        }
        else
        {
            if (receipt.ApplicationsComplete != true) return null;
            if (pickup)
            {
                // Only on pickup, when the agent actually has an automatic run waiting. Resolve
                // the single host again so a changed path or externally managed app cannot slip through.
                var row = (await paths.GetStatusesAsync(host.SerialNumber, cancellationToken))
                    .FirstOrDefault(a => a.ApplicationName == name);
                var path = await paths.ResolveForHostAsync(host.SerialNumber, name, cancellationToken);
                if (row is not { UpdateAvailable: true, Script: not null, ScriptSignature: not null } ||
                    path?.Platform != platform || path.LatestVersion != row.LatestVersion) return null;
                installation = new(host.Id, name, row.InstalledVersion, true, platform, true, false, row.LatestVersion);
            }
            if (installation is not { Signed: true, UpdateAvailable: true, PerUserOnly: false } ||
                installation.HostId != host.Id || installation.ApplicationName != name || installation.Platform != platform)
                return null;
            (kind, key, version, target, reported) = (CpeSubjectKind.Application, CpeMapping.Normalize(name),
                installation.Version, installation.LatestVersion, receipt.ApplicationsUtc);
        }
        var now = time.GetUtcNow();
        if (reported == null || reported > now || now - reported >= KevInventoryBuilder.InventoryMaxAge ||
            !KevEvidence.Fresh(_catalogue, now)) return null;
        var cutoff = now - PatchKnownExploitedCommand.ScheduleFirst;
        foreach (var p in _proofs[(kind, key, version)])
        {
            if (expectedCve != null && expectedCve != p.Cve) continue;
            if (p.Checked == null || p.Checked > now || now - p.Checked >= _assessmentAge ||
                !ReachesFix(version, target, p.UpperBound)) continue;

            if (p.Cisa)
            {
                var manual = requester == IAutomaticPatchGuard.ManualKevRequester && expectedCve == p.Cve;
                if ((manual || requester == PatchKnownExploitedCommand.Requester) && NativeMatch(host, p, now, manual))
                    return p.Cve;
                continue;
            }
            if (requester == PatchKnownExploitedCommand.VulnCheckRequester && p.VulnCheck <= cutoff) return p.Cve;
            if (requester == PatchKnownExploitedCommand.CriticalRequester &&
                p.Score >= PatchKnownExploitedCommand.CriticalScore && p.Published <= cutoff) return p.Cve;
        }
        return null;
    }

    private bool NativeMatch(Host host, Proof p, DateTimeOffset now, bool manual)
    {
        if (_reading == null || _detections == null || !_reading.Refresh.IsCurrent(now) ||
            _reading.Refresh.Coverage?.CatalogueUtc != _catalogue || string.IsNullOrWhiteSpace(host.SerialNumber))
            return false;
        var cutoff = now - PatchKnownExploitedCommand.ScheduleFirst;
        return _detections[(host.Id, p.Cve)].Any(f => (manual || f.FoundAt < cutoff) &&
            !string.IsNullOrWhiteSpace(f.Serial) && AssetRecord.NormalizeSerial(f.Serial) == AssetRecord.NormalizeSerial(host.SerialNumber) &&
            f.Products?.Any(product => !product.Held && !product.PerUser && product.MappingId == p.Mapping &&
                product.OperatingSystem == (p.Kind == CpeSubjectKind.OperatingSystem) &&
                product.SubjectKey == p.Subject && product.Version == p.Version) == true);
    }

    public async Task<IReadOnlyList<string>> BrowserCvesAsync(Host host, string name, string version, string target,
        CancellationToken cancellationToken)
    {
        if (host.DeletedAtUtc != null || ForcedRunRules.IsServer(host) || !ForcedRunRules.IsReachable(host, time.GetUtcNow()))
            return [];
        if (_receipts == null) await LoadAsync(host.Id, null, cancellationToken);
        var now = time.GetUtcNow();
        if (_proofs == null || !_receipts!.TryGetValue(host.Id, out var receipt) || receipt.ApplicationsComplete != true ||
            receipt.ApplicationsUtc is not { } at || at > now || now - at >= KevInventoryBuilder.InventoryMaxAge ||
            !KevEvidence.Fresh(_catalogue, now)) return [];

        // The browser uses its own updater. A newer path alone cannot prove a fix.
        return _proofs[(CpeSubjectKind.Application, CpeMapping.Normalize(name), version)]
            .Where(p => p.Checked <= now && p.Checked > now - _assessmentAge && ReachesFix(version, target, p.UpperBound))
            .Where(p => p.Cisa ? NativeMatch(host, p, now, manual: false)
                : p.VulnCheck <= now - PatchKnownExploitedCommand.ScheduleFirst)
            .Select(p => p.Cve).Distinct().Order(StringComparer.Ordinal).ToList();
    }

    public static bool ReachesFix(string installed, string? target, string? upperBound)
    {
        static bool Numeric(string? version) => !string.IsNullOrEmpty(version) && version.Split('.').All(part =>
            int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _));
        return Numeric(installed) && Numeric(target) && Numeric(upperBound) &&
            VersionComparer.IsNewer(upperBound, installed) && !VersionComparer.IsNewer(upperBound, target!);
    }

    private async Task LoadAsync(Guid? host, KevReading? plan, CancellationToken cancellationToken)
    {
        var settings = await db.VulnerabilitySettings.AsNoTracking().Where(s => s.KevValidatedUtc != null && s.KevValidatedUtc == s.KevRefreshedUtc)
            .Select(s => new { s.Enabled, s.KevRefreshedUtc, s.SyncIntervalHours }).SingleOrDefaultAsync(cancellationToken);
        _receipts = [];
        if (settings is not { Enabled: true }) return;
        _catalogue = settings.KevRefreshedUtc;
        _assessmentAge = TimeSpan.FromHours(2 * settings.SyncIntervalHours);
        _receipts = await db.SoftwareInventoryReceipts.AsNoTracking().Where(r => host == null || r.HostId == host)
            .ToDictionaryAsync(r => r.HostId, cancellationToken);
        var proofs = await (
            from m in db.VulnerabilityMatches.AsNoTracking()
            join a in db.CpeAssessments on m.CpeAssessmentId equals a.Id
            join mapping in db.CpeMappings.WithoutComponentConflicts() on a.CpeMappingId equals mapping.Id
            join v in db.Vulnerabilities on m.VulnerabilityId equals v.Id
            where mapping.Status == CpeMappingStatus.Confirmed && a.LastError == null &&
                (host == null || mapping.SubjectKind == CpeSubjectKind.OperatingSystem ||
                    db.InstalledApplications.Any(i => i.HostId == host && i.Name.ToLower() == mapping.SubjectKey &&
                        i.Version == a.Version && !i.PerUserOnly)) &&
                a.ApplicabilityCheckedUtc != null && a.LastAssessedUtc == a.ApplicabilityCheckedUtc &&
                m.VersionProvenUtc == a.LastAssessedUtc && m.AffectedBeforeVersion != null &&
                (v.KnownExploited || v.VulnCheckAddedUtc != null || v.CvssBaseScore >= PatchKnownExploitedCommand.CriticalScore) &&
                !db.CveNotAffected.Any(o => o.CpeMappingId == mapping.Id && o.CveId == v.CveId &&
                    (o.Versions == null || (o.Vendor == mapping.Vendor && o.Product == mapping.Product && o.Versions.Contains(a.Version))))
            select new Proof(mapping.Id, mapping.SubjectKind, mapping.SubjectKey, a.Version, v.CveId,
                m.VersionProvenUtc, m.AffectedBeforeVersion, v.KnownExploited, v.VulnCheckAddedUtc, v.CvssBaseScore, v.PublishedUtc))
            .ToListAsync(cancellationToken);
        _proofs = proofs.ToLookup(p => (p.Kind, p.Subject, p.Version));
        if (proofs.Any(p => p.Cisa))
        {
            _reading = plan ?? await exposures.ReadAsync(cancellationToken);
            // Validate the immutable generation once. Each target rechecks its deadline.
            if (_reading?.IsCurrent(time.GetUtcNow()) == true)
                _detections = _reading.Findings.ToLookup(f => (f.HostId, f.Cve));
        }
    }
}
