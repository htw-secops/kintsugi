using Kintsugi.Application.HostActivity.Queries.GetHostActivity;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Autonomy;

public enum CauseCategory { Disconnected, Restart, Maintenance, Failure, ReleaseUpgrade }

/// <summary>A device that is held up by one cause.</summary>
/// <param name="Days">How long it has been held up. The unit the cost of a cause is added up in.</param>
/// <param name="PatchNowEligible">Patch now can act on it: a Windows host held up by a failed Windows
/// update, one with a Windows update waiting, or one whose feature upgrade waits out the three days after a failed try
/// (which Patch now lifts). Never a restart-pending host (Patch now restarts only
/// when its own install says Windows needs one) and never an application failure.</param>
public record CauseDevice(Guid HostId, string Hostname, bool Connected, bool PatchNowEligible, double Days, string Detail);

public record CauseEntry(
    string Key,
    string Title,
    CauseCategory Category,
    bool Measured,
    string? Explanation,
    string? SuggestedFix,
    IReadOnlyList<CauseDevice> Devices)
{
    /// <summary>Device-days of waiting: each device's days held up, added together. It ranks causes by how
    /// much they slow patching down, which the number of devices alone does not.</summary>
    public double DeviceDays => Math.Round(Devices.Sum(d => d.Days), 1);

    public int PatchNowConnected => Devices.Count(d => d.PatchNowEligible && d.Connected);

    public int PatchNowOffline => Devices.Count(d => d.PatchNowEligible && !d.Connected);
}

/// <summary>
/// Works out what is holding patching up and which devices are in each cause. Pure, so the page, the
/// KPI snapshots and Patch now by cause all read the same answer.
/// </summary>
public static class AutonomyCauseAnalyzer
{
    public const string Disconnected = "disconnected";
    public const string Restart = "restart";
    public const string Maintenance = "maintenance";
    public const string FeatureUpgradeRetry = "feature-upgrade-retry";
    public const string FalconRepair = "falcon-repair";
    public const string FailurePrefix = "failure:";

    /// <summary>Linux only and report only (IP-1341): Ubuntu has fixed an exploited or critical CVE in a newer LTS but
    /// not in the release the device runs. Nothing patches it and nothing runs a release upgrade, so it is never
    /// Patch-now eligible and is left out of the page's totals.</summary>
    public const string ReleaseUpgrade = "release-upgrade";

    public static IReadOnlyList<CauseEntry> Analyze(
        IReadOnlyList<Host> hosts,
        IReadOnlyList<PatchFailureDto> openFailures,
        IReadOnlyDictionary<Guid, int> appUpdates,
        DateTimeOffset now,
        IReadOnlyList<FalconRepairRoute>? openFalconRoutes = null,
        IReadOnlyDictionary<Guid, Vulnerabilities.ReleaseUpgradeDto>? releaseUpgrades = null)
    {
        var byId = hosts.ToDictionary(h => h.Id);
        bool Windows(Host h) => h.OperatingSystem?.Contains("Windows", StringComparison.OrdinalIgnoreCase) ?? false;

        var disconnected = hosts
            .Where(h => h.StatusAt(now) == HostStatus.Offline)
            .Select(h => (Host: h, Waiting: (h.OperatingSystemUpdateAvailable == true ? 1 : 0) + appUpdates.GetValueOrDefault(h.Id)))
            .Where(x => x.Waiting > 0)
            .Select(x => new CauseDevice(
                x.Host.Id,
                x.Host.Hostname,
                Connected: false,
                // It will take the request when it checks in, which is what "offline" patchable means.
                PatchNowEligible: !x.Host.IsInMaintenance(now) && Windows(x.Host) && x.Host.OperatingSystemUpdateAvailable == true,
                Days: DaysSince(x.Host.LastSeenUtc, now),
                Detail: $"offline {Ago(x.Host.LastSeenUtc, now) ?? "since it was registered"} · {x.Waiting} update{(x.Waiting == 1 ? "" : "s")} waiting"))
            .OrderByDescending(d => d.Days)
            .ToList();

        var restart = hosts
            .Where(h => h.RestartRequiredSinceUtc is not null)
            .Select(h => new CauseDevice(
                h.Id,
                h.Hostname,
                Connected: h.StatusAt(now) == HostStatus.Online,
                PatchNowEligible: false,
                Days: DaysSince(h.RestartRequiredSinceUtc, now),
                Detail: $"restart pending {Ago(h.RestartRequiredSinceUtc, now)}{(h.RestartRequiredBecause is null ? "" : " · " + h.RestartRequiredBecause)}"))
            .OrderByDescending(d => d.Days)
            .ToList();

        var maintenance = hosts
            .Where(h => h.IsInMaintenance(now))
            .Select(h => new CauseDevice(
                h.Id,
                h.Hostname,
                Connected: h.StatusAt(now) == HostStatus.Online,
                PatchNowEligible: false,
                Days: DaysSince(h.MaintenanceSinceUtc, now),
                Detail: $"in maintenance {Ago(h.MaintenanceSinceUtc, now)}"
                    + (h.MaintenanceUntilUtc is null ? " · until an administrator ends it" : $" · ends {h.MaintenanceUntilUtc:yyyy-MM-dd HH:mm} UTC")
                    + (h.MaintenanceReason is null ? "" : " · " + h.MaintenanceReason)))
            .OrderByDescending(d => d.Days)
            .ToList();

        // The agent waits three days after a failed feature upgrade before it tries again, and Patch now lifts that wait
        // (IP-1177): this is the cause's Patch now, for every such PC at once. Only a PC whose agent says so
        // (GetHostActivityQueryHandler.FeatureUpgradeRow's RetryPausedSince), which only an agent that lifts it does.
        var featureUpgradeRetry = hosts
            .Where(Windows)
            .Select(h => (Host: h, Row: GetHostActivityQueryHandler.FeatureUpgradeRow(h)))
            .Where(x => x.Row?.RetryPausedSince is not null)
            .Select(x => new CauseDevice(
                x.Host.Id,
                x.Host.Hostname,
                Connected: x.Host.StatusAt(now) == HostStatus.Online,
                PatchNowEligible: !x.Host.IsInMaintenance(now),
                Days: DaysSince(x.Row!.RetryPausedSince, now),
                Detail: $"{x.Row.AvailableVersion} · last try failed {Ago(x.Row.RetryPausedSince, now)} ago"))
            .OrderByDescending(d => d.Days)
            .ToList();

        // A PC whose CrowdStrike is being taken off for a repair install and put back (IP-1342). Patch now cannot help it: it is
        // waiting on the route, which an administrator started.
        var falconRepair = (openFalconRoutes ?? [])
            .Where(r => byId.ContainsKey(r.HostId))
            .Select(r => new CauseDevice(
                r.HostId,
                byId[r.HostId].Hostname,
                Connected: byId[r.HostId].StatusAt(now) == HostStatus.Online,
                PatchNowEligible: false,
                Days: DaysSince(r.RequestedAtUtc, now),
                Detail: $"{r.State} · started {Ago(r.RequestedAtUtc, now)} ago"))
            .OrderByDescending(d => d.Days)
            .ToList();

        var causes = new List<CauseEntry>
        {
            new(Disconnected, "Disconnected: has not checked in", CauseCategory.Disconnected, true,
                "The device is off, asleep or off the network. Kintsugi cannot reach it, so nothing can be tried. It is not a fault.",
                "Check it is switched on and on a network. A Patch now request is kept for 24 hours and starts when it checks in.",
                disconnected),
            new(Restart, "Updated, restart pending", CauseCategory.Restart, true,
                "The updates are installed but the device has not restarted, usually because the person keeps postponing it.",
                "Ask the person to restart. A shorter delay budget in the Patching Policy forces a postponed restart sooner.",
                restart),
            new(Maintenance, "In maintenance mode", CauseCategory.Maintenance, true,
                "An administrator put the device in maintenance mode, usually to fix something. Kintsugi gives it no patch work and refuses Patch now until it ends. The device stays on and keeps checking in. Operating-system updates, baselines and agent updates still run.",
                "Finish the work, then end maintenance mode on the host. Set an end time next time so it is not forgotten.",
                maintenance),
        };

        // Listed only while a PC is in it, like a failure: the three above are the page's fixed rows.
        if (featureUpgradeRetry.Count > 0)
        {
            causes.Add(new(FeatureUpgradeRetry, "Feature upgrade waiting three days after a failed try", CauseCategory.Failure, true,
                "The last try at the Windows feature upgrade failed, so the agent waits three days before it tries again: an upgrade "
                    + "usually fails for the PC's own reasons (a driver, an application, disk space), which an hour does not change.",
                "Patch now lifts the wait: each device tries the upgrade again straight away, after its ordinary Windows updates, "
                    + "on mains power and with no restart pending. If it fails again, read the Windows row on Failed Updates.",
                featureUpgradeRetry));
        }

        if (falconRepair.Count > 0)
        {
            causes.Add(new(FalconRepair, "CrowdStrike is being removed for a repair install", CauseCategory.Failure, true,
                "A Windows repair install rolled back on a CrowdStrike driver, so an administrator started the repair route: CrowdStrike comes off this PC, "
                    + "the repair runs again, and Kintsugi puts CrowdStrike back. The PC is without CrowdStrike for part of that time.",
                "Nothing, while the route runs: it puts CrowdStrike back by itself, usually within 2 to 4 hours of the PC's restart. Open the device page to see its step; "
                    + "a failed route says why and still puts CrowdStrike back.",
                falconRepair));
        }

        var failureCauses = openFailures
            .Where(f => byId.ContainsKey(f.HostId))
            .GroupBy(f => f.CauseTitle ?? "An application update failed")
            .Select(g =>
            {
                var devices = g
                    .Select(f => new CauseDevice(
                        f.HostId,
                        f.Hostname,
                        Connected: byId[f.HostId].StatusAt(now) == HostStatus.Online,
                        PatchNowEligible: !byId[f.HostId].IsInMaintenance(now) && Windows(byId[f.HostId]) && f.IsOperatingSystemUpdate,
                        Days: DaysSince(f.FirstFailedUtc, now),
                        Detail: $"{(f.IsOperatingSystemUpdate ? "" : f.ApplicationName + " · ")}failed {f.FailureCount} time{(f.FailureCount == 1 ? "" : "s")} · since {f.FirstFailedUtc:yyyy-MM-dd}"))
                    .OrderByDescending(d => d.Days)
                    .ToList();
                return new CauseEntry(
                    FailurePrefix + Slug(g.Key),
                    g.Key,
                    CauseCategory.Failure,
                    true,
                    g.Select(f => f.CauseExplanation).FirstOrDefault(e => e is not null)
                        ?? "The upgrade script for an application errors on these devices.",
                    g.Select(f => f.SuggestedFix).FirstOrDefault(x => x is not null)
                        ?? "Open Failed Updates, read the error and repair the script once: it fixes every device with the same script.",
                    devices);
            })
            .OrderByDescending(c => c.Devices.Count);

        causes.AddRange(failureCauses);

        // Last, after every patching cause: it is a finding to report, not a delay Kintsugi can shorten.
        var upgrading = (releaseUpgrades ?? new Dictionary<Guid, Vulnerabilities.ReleaseUpgradeDto>())
            .Where(kv => byId.ContainsKey(kv.Key))
            .Select(kv => new CauseDevice(
                kv.Key, byId[kv.Key].Hostname, Connected: byId[kv.Key].StatusAt(now) == HostStatus.Online, PatchNowEligible: false,
                Days: 0, Detail: $"Ubuntu {kv.Value.FromRelease} · {kv.Value.Cves.Count} CVE{(kv.Value.Cves.Count == 1 ? "" : "s")} · needs {kv.Value.ToRelease} or later"))
            .OrderBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (upgrading.Count > 0)
        {
            causes.Add(new(ReleaseUpgrade, "Linux: only a release upgrade clears it", CauseCategory.ReleaseUpgrade, true,
                "Ubuntu has fixed an exploited or critical vulnerability in a newer long-term release but has decided not to fix it in the "
                    + "release this device runs. Patching cannot clear it, so this is not a patching failure.",
                "Plan a move to the newer release (report only: Kintsugi never runs a release upgrade). Until then the device's page says which CVEs wait on it.",
                upgrading));
        }

        return causes;
    }

    public static string Slug(string text)
    {
        var chars = text.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private static double DaysSince(DateTimeOffset? when, DateTimeOffset now) =>
        when is null ? 0 : Math.Max(0, Math.Round((now - when.Value).TotalDays, 1));

    /// <summary>"5 days", "9 hours", "12 minutes"; null for a time never reported.</summary>
    public static string? Ago(DateTimeOffset? when, DateTimeOffset now)
    {
        if (when is null)
        {
            return null;
        }

        var span = now - when.Value;
        if (span.TotalDays >= 1)
        {
            var days = (int)span.TotalDays;
            return $"{days} day{(days == 1 ? "" : "s")}";
        }

        if (span.TotalHours >= 1)
        {
            var hours = (int)span.TotalHours;
            return $"{hours} hour{(hours == 1 ? "" : "s")}";
        }

        var minutes = Math.Max(0, (int)span.TotalMinutes);
        return $"{minutes} minute{(minutes == 1 ? "" : "s")}";
    }
}
