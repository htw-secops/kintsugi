using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.DeviceHealth;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Autonomy;

/// <summary>What the cause analysis and the KPIs are worked out from, read once and the same way for the
/// page, the daily snapshot and Patch now by cause. Servers are not in it (<see cref="FleetFigures"/>).</summary>
public record AutonomyInputs(
    IReadOnlyList<Host> Hosts,
    IReadOnlyList<PatchFailureDto> OpenFailures,
    IReadOnlyDictionary<Guid, int> AppUpdates,
    IReadOnlyList<HostHealthAssessment> Health,
    AutonomyHolds? Holds = null,
    IReadOnlyList<FalconRepairRoute>? OpenFalconRoutes = null,
    IReadOnlyDictionary<Guid, Vulnerabilities.ReleaseUpgradeDto>? ReleaseUpgrades = null)
{
    public static async Task<AutonomyInputs> LoadAsync(
        IHostRepository hosts,
        IPatchFailureRepository failures,
        IUpgradePathRepository upgradePaths,
        IHostUpdateDownloadRepository downloads,
        IForcedPatchRunRepository forcedRuns,
        IWindowsPatchBaselineRepository baselines,
        CancellationToken cancellationToken,
        IHostEventRepository? events = null,
        IFalconRepairRouteRepository? falconRoutes = null,
        Vulnerabilities.HostVendorVerdictReader? verdicts = null)
    {
        // End-user devices only (IP-1129): a server is left out of every figure here, so its failures, updates
        // and health events are too, and Patch now by cause never reaches one. See FleetFigures.
        var all = FleetFigures.EndUserDevices(await hosts.GetAllAsync(cancellationToken));
        var ids = all.Select(h => h.Id).ToHashSet();
        var open = (await failures.GetAllAsync(cancellationToken))
            .Where(f => f.Resolution == PatchFailureResolution.Outstanding && ids.Contains(f.HostId))
            .ToList();
        var statuses = await upgradePaths.GetInstallationPatchStatusesAsync(cancellationToken);
        var appUpdates = statuses
            .Where(s => s.UpdateAvailable == true)
            .GroupBy(s => s.HostId)
            .ToDictionary(g => g.Key, g => g.Count());

        // Only what the page and the daily snapshot need: Patch now and the paged devices do not read health.
        IReadOnlyList<HostHealthAssessment> health = [];
        if (events is not null)
        {
            var now = DateTimeOffset.UtcNow;
            var known = all.Select(h => h.Id).ToHashSet();
            health = HostHealthAssessor
                .AssessAll((await events.GetHealthEventsSinceAsync(now.AddDays(-30), cancellationToken)).Where(e => known.Contains(e.HostId)), now);
        }

        // The "why is it behind" causes (IP-1333). Blocked rows and forced runs of a server are dropped by the analyzer, which
        // only looks up the hosts it was given.
        var windowsBaselines = await baselines.GetAllAsync(cancellationToken);
        var behind = new Dictionary<Guid, string>();
        foreach (var h in all)
        {
            if (WindowsPatchCompliance.Behind(h.OperatingSystem, h.OperatingSystemVersionId, windowsBaselines) is { } sentence)
            {
                behind[h.Id] = sentence;
            }
        }

        var holds = new AutonomyHolds(
            (await downloads.GetBlockedAsync(cancellationToken)).Where(d => ids.Contains(d.HostId)).ToList(),
            behind,
            (await forcedRuns.GetUnexpiredAsync(DateTimeOffset.UtcNow, cancellationToken)).Where(r => ids.Contains(r.HostId)).ToList());

        

        // The CrowdStrike repair route (IP-1342): a PC with one open is a cause of its own, only while it is open.
        var routes = falconRoutes is null ? null : (await falconRoutes.GetOpenAsync(cancellationToken)).Where(r => ids.Contains(r.HostId)).ToList();

        // Linux hosts on an Ubuntu release only a newer one clears (IP-1341): read only where a handler asks for the cause.
        var upgrades = verdicts is null ? null : await verdicts.ReleaseUpgradesAsync(
            all.Where(h => !string.IsNullOrWhiteSpace(h.OperatingSystemId))
                .Select(h => new Vulnerabilities.HostVendorVerdictReader.HostFacts(h.Id, h.OperatingSystemId, h.OperatingSystemVersionId)).ToList(),
            cancellationToken);

        return new AutonomyInputs(all, open, appUpdates, health, holds, routes, upgrades);
    }

    public IReadOnlyList<CauseEntry> Causes(DateTimeOffset now) => AutonomyCauseAnalyzer.Analyze(Hosts, OpenFailures, AppUpdates, now, Holds, OpenFalconRoutes, ReleaseUpgrades);
}
