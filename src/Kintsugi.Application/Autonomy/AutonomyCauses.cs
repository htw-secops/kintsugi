using Kintsugi.Application.HostActivity.Queries.GetHostActivity;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Autonomy;

public enum CauseCategory { Disconnected, Restart, Maintenance, Failure, ReleaseUpgrade, Stock, Exposed }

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

/// <summary>What the four "why is it behind" causes are read from, besides the hosts: loaded by the caller, so the
/// analyzer stays pure (IP-1333).</summary>
/// <param name="BlockedDownloads">Stored update-download rows the agent says it did not try (<c>BLOCKED</c>): the reason
/// is in <see cref="HostUpdateDownload.Detail"/> (<c>low_battery</c>, <c>low_disk</c>).</param>
/// <param name="BehindBaseline">Host ids whose Windows build is below its baseline minimum, with the sentence that says so
/// (<see cref="Kintsugi.Application.Hosts.WindowsPatchCompliance.Behind"/>), judged without the stale check.</param>
/// <param name="UncollectedRuns">Forced runs not expired, whichever host and whether or not collected; the analyzer keeps the
/// uncollected ones.</param>
public record AutonomyHolds(
    IReadOnlyList<HostUpdateDownload> BlockedDownloads,
    IReadOnlyDictionary<Guid, string> BehindBaseline,
    IReadOnlyList<ForcedPatchRun> UncollectedRuns)
{
    public static readonly AutonomyHolds None = new([], new Dictionary<Guid, string>(), []);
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
    public const string HeldBattery = "held-battery";
    public const string HeldDisk = "held-disk";
    public const string PatchNowUnclaimed = "patch-now-unclaimed";
    public const string FalconRepair = "falcon-repair";
    public const string StockReady = "stock-ready";
    public const string DeadAgent = "dead-agent";
    public const string UnassignedExposed = "unassigned-exposed";
    public const string FailurePrefix = "failure:";

    /// <summary>Linux only and report only (IP-1341): Ubuntu has fixed an exploited or critical CVE in a newer LTS but
    /// not in the release the device runs. Nothing patches it and nothing runs a release upgrade, so it is never
    /// Patch-now eligible and is left out of the page's totals.</summary>
    public const string ReleaseUpgrade = "release-upgrade";

    /// <summary>The agent's fixed phrase (<c>feature_update::host_blocks</c>) for a feature upgrade held by battery.</summary>
    public const string OnBatteryPhrase = "this PC is on battery";

    /// <summary>A Patch now that was requested this long ago and not collected, by a PC that has checked in since, is not being picked up.</summary>
    public static readonly TimeSpan UnclaimedAfter = TimeSpan.FromHours(2);

    public static IReadOnlyList<CauseEntry> Analyze(
        IReadOnlyList<Host> hosts,
        IReadOnlyList<PatchFailureDto> openFailures,
        IReadOnlyDictionary<Guid, int> appUpdates,
        DateTimeOffset now,
        AutonomyHolds? holds = null,
        IReadOnlyList<FalconRepairRoute>? openFalconRoutes = null,
        IReadOnlyDictionary<Guid, Vulnerabilities.ReleaseUpgradeDto>? releaseUpgrades = null,
        FleetHygiene? hygiene = null)
    {
        holds ??= AutonomyHolds.None;
        hygiene ??= FleetHygiene.None;
        var byId = hosts.ToDictionary(h => h.Id);
        bool Windows(Host h) => h.OperatingSystem?.Contains("Windows", StringComparison.OrdinalIgnoreCase) ?? false;

        // IP-1343. A host is listed in one of these three first, in this order, and then not in "disconnected":
        // unassigned and badly exposed, then an agent that is dead while CrowdStrike sees the PC, then plain offline.
        // Stock (ready or retiring) is never on a "call the user" list; retiring stock is not in `hosts` at all.
        var unassignedExposed = (hygiene.SnipeAvailable ? hosts.Concat(hygiene.RetiringHosts) : [])
            .Where(h => hygiene.MembershipOf(h.Id) != FleetMembership.InUse
                && h.LastSeenUtc is { } seen && now - seen > FleetHygiene.UnassignedOfflineAfter
                && hygiene.Exposure.TryGetValue(h.Id, out var e) && (e.Kev > 0 || e.Cves > FleetHygiene.ExposedCveThreshold))
            .Select(h =>
            {
                var e = hygiene.Exposure[h.Id];
                return new CauseDevice(
                    h.Id, h.Hostname, Connected: false, PatchNowEligible: false, Days: DaysSince(h.LastSeenUtc, now),
                    Detail: $"{(hygiene.MembershipOf(h.Id) == FleetMembership.Unknown ? "Snipe-IT record missing or duplicated" : "in stock, not checked out")} · offline {Ago(h.LastSeenUtc, now)}"
                        + $" · {(e.Kev > 0 ? $"{e.Kev} known-exploited, " : "")}{e.Cves:N0} CVE matches");
            })
            .OrderByDescending(d => d.Days)
            .ToList();
        var unassignedIds = unassignedExposed.Select(d => d.HostId).ToHashSet();

        var deadAgent = hosts
            .Where(h => !unassignedIds.Contains(h.Id) && !hygiene.IsStock(h.Id)
                && hygiene.CrowdStrikeSeen.TryGetValue(h.Id, out var cs) && FleetHygiene.IsDeadAgent(h.LastSeenUtc, cs, now))
            .Select(h => new CauseDevice(
                h.Id, h.Hostname, Connected: false, PatchNowEligible: false, Days: DaysSince(h.LastSeenUtc, now),
                Detail: $"Seen by CrowdStrike {Ago(hygiene.CrowdStrikeSeen[h.Id], now)} ago, last checked in to Kintsugi {Ago(h.LastSeenUtc, now)} ago: the agent isn't reaching the server"))
            .OrderByDescending(d => d.Days)
            .ToList();
        var deadIds = deadAgent.Select(d => d.HostId).ToHashSet();

        var disconnected = hosts
            .Where(h => h.StatusAt(now) == HostStatus.Offline && !unassignedIds.Contains(h.Id) && !deadIds.Contains(h.Id) && !hygiene.IsStock(h.Id))
            .Select(h => (
                Host: h,
                Waiting: (h.OperatingSystemUpdateAvailable == true ? 1 : 0) + appUpdates.GetValueOrDefault(h.Id),
                // Off before the update shipped, so it reported nothing waiting: its build says it is behind (IP-1333).
                Behind: Windows(h) && holds.BehindBaseline.TryGetValue(h.Id, out var behind) ? behind : null))
            .Where(x => x.Waiting > 0 || x.Behind is not null)
            .Select(x => new CauseDevice(
                x.Host.Id,
                x.Host.Hostname,
                Connected: false,
                // It will take the request when it checks in (a request waits 24 hours for it), which is what "offline" patchable means.
                PatchNowEligible: !x.Host.IsInMaintenance(now) && Windows(x.Host) && (x.Host.OperatingSystemUpdateAvailable == true || x.Behind is not null),
                Days: DaysSince(x.Host.LastSeenUtc, now),
                Detail: x.Waiting > 0
                    ? $"offline {Ago(x.Host.LastSeenUtc, now) ?? "since it was registered"} · {x.Waiting} update{(x.Waiting == 1 ? "" : "s")} waiting"
                    : $"offline {Ago(x.Host.LastSeenUtc, now) ?? "since it was registered"} · {x.Behind}"))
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

        // Held by the PC itself (IP-1333). A stored download row says BLOCKED with why; a feature upgrade says it in its note.
        var blocked = holds.BlockedDownloads
            .Where(d => d.State == UpdateDownloadState.Blocked && byId.TryGetValue(d.HostId, out var h) && Windows(h))
            .ToLookup(d => d.Detail ?? string.Empty);

        CauseDevice HeldDevice(Host h, int waiting, DateTimeOffset? since, string what) => new(
            h.Id,
            h.Hostname,
            Connected: h.StatusAt(now) == HostStatus.Online,
            PatchNowEligible: false,
            Days: DaysSince(since, now),
            Detail: $"{what} · {waiting} update{(waiting == 1 ? "" : "s")} waiting"
                + (since is null ? "" : $" since {Ago(since, now)} ago"));

        var onBattery = hosts
            .Where(Windows)
            .Select(h => (
                Host: h,
                Rows: blocked["low_battery"].Where(d => d.HostId == h.Id).ToList(),
                Upgrade: GetHostActivityQueryHandler.FeatureUpgradeRow(h) is { } row
                    && row.Note?.Contains(OnBatteryPhrase, StringComparison.OrdinalIgnoreCase) == true))
            .Where(x => x.Rows.Count > 0 || x.Upgrade)
            .Select(x => HeldDevice(
                x.Host,
                x.Rows.Count + (x.Upgrade ? 1 : 0),
                x.Rows.Count == 0 ? null : x.Rows.Min(d => d.LastChangedUtc),
                "on battery"))
            .OrderByDescending(d => d.Days)
            .ToList();

        var lowDisk = hosts
            .Where(Windows)
            .Select(h => (Host: h, Rows: blocked["low_disk"].Where(d => d.HostId == h.Id).ToList()))
            .Where(x => x.Rows.Count > 0)
            .Select(x => HeldDevice(x.Host, x.Rows.Count, x.Rows.Min(d => d.LastChangedUtc), "low on disk space"))
            .OrderByDescending(d => d.Days)
            .ToList();

        // A Patch now the PC never took although it has checked in since: its work poll is stuck.
        var unclaimed = holds.UncollectedRuns
            // Two uncollected runs are deliberate, not a stuck poll (ClaimForcedPatchRunsCommandHandler): a host in maintenance mode
            // keeps its run, and an automatic run (AutomaticCve) is left when its second guard check refuses it.
            .Where(r => r.CollectedUtc is null && r.AutomaticCve is null && now - r.RequestedUtc > UnclaimedAfter
                && byId.TryGetValue(r.HostId, out var runHost) && !runHost.IsInMaintenance(now))
            .GroupBy(r => r.HostId)
            .Select(g => (Host: byId[g.Key], Run: g.OrderBy(r => r.RequestedUtc).First()))
            .Where(x => x.Host.LastSeenUtc is { } seen && seen - x.Run.RequestedUtc > UnclaimedAfter)
            .Select(x => new CauseDevice(
                x.Host.Id,
                x.Host.Hostname,
                Connected: x.Host.StatusAt(now) == HostStatus.Online,
                PatchNowEligible: false,
                Days: DaysSince(x.Run.RequestedUtc, now),
                Detail: $"Patch now for {x.Run.ApplicationName} requested {Ago(x.Run.RequestedUtc, now)} ago; last check-in {Ago(x.Host.LastSeenUtc, now)} ago"))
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

        // Ready stock is counted and must be patched before it is issued (IP-1343); retiring stock is not counted at all.
        var stockReady = hosts
            .Where(h => hygiene.MembershipOf(h.Id) == FleetMembership.StockReady && !unassignedIds.Contains(h.Id))
            .Select(h => (Host: h, Waiting: (h.OperatingSystemUpdateAvailable == true ? 1 : 0) + appUpdates.GetValueOrDefault(h.Id),
                Behind: Windows(h) && holds.BehindBaseline.TryGetValue(h.Id, out var behind) ? behind : null))
            .Where(x => x.Waiting > 0 || x.Behind is not null)
            .Select(x => new CauseDevice(
                x.Host.Id, x.Host.Hostname, Connected: x.Host.StatusAt(now) == HostStatus.Online,
                PatchNowEligible: !x.Host.IsInMaintenance(now) && Windows(x.Host) && (x.Host.OperatingSystemUpdateAvailable == true || x.Behind is not null),
                Days: DaysSince(x.Host.LastSeenUtc, now),
                Detail: x.Waiting > 0 ? $"{x.Waiting} update{(x.Waiting == 1 ? "" : "s")} waiting" : x.Behind!))
            .OrderByDescending(d => d.Days)
            .ToList();

        var causes = new List<CauseEntry>();
        if (unassignedExposed.Count > 0)
        {
            causes.Add(new(UnassignedExposed, "Unassigned, offline and exposed", CauseCategory.Exposed, true,
                "Nobody has this device (Snipe-IT shows it as stock, or has no single record of it), it has not checked in for over a week, and it holds a known-exploited "
                    + "vulnerability or more than 1,000 CVE matches. Nobody is using it, so nobody will notice it is behind.",
                "Decide once: wipe or dispose of it, or switch it on so it patches. Kintsugi cannot patch a device that is off.",
                unassignedExposed));
        }

        if (deadAgent.Count > 0)
        {
            causes.Add(new(DeadAgent, "Agent not reaching the server", CauseCategory.Disconnected, true,
                "CrowdStrike has seen the PC in the last day, so it is on and online, but the Kintsugi agent has not checked in for a day or more: "
                    + "the agent is stopped, or cannot reach the server.",
                "Check the Kintsugi service on the PC and that it can reach the server; if the agent cannot be fixed, reinstall it.",
                deadAgent));
        }

        causes.AddRange(new List<CauseEntry>
        {
            new(Disconnected, "Disconnected: has not checked in", CauseCategory.Disconnected, true,
                "The device is off, asleep or off the network. Kintsugi cannot reach it, so nothing can be tried. It is not a fault.",
                "Check it is switched on and on a network. A Patch now request is kept for 24 hours and starts when it checks in.",
                disconnected),
            new(Restart, "Updated, restart pending", CauseCategory.Restart, true,
                "The updates are installed but the device has not restarted, usually because the person keeps postponing it.",
                "Kintsugi restarts it by itself on the Restart Policy's schedule, after its notice and warnings. A PC that stays here is on a department rule, exempt, or was switched off.",
                restart),
            new(Maintenance, "In maintenance mode", CauseCategory.Maintenance, true,
                "An administrator put the device in maintenance mode, usually to fix something. Kintsugi gives it no patch work and refuses Patch now until it ends. The device stays on and keeps checking in. Operating-system updates, baselines and agent updates still run.",
                "Finish the work, then end maintenance mode on the host. Set an end time next time so it is not forgotten.",
                maintenance),
        });

        if (stockReady.Count > 0)
        {
            causes.Add(new(StockReady, "In stock: patch before it is issued", CauseCategory.Stock, true,
                "The device is in stock and ready to issue, but it is not up to date. It will go to a person behind.",
                "Switch it on and let it patch (Patch now), or check it has the Kintsugi agent, before it is issued.",
                stockReady));
        }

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

        if (onBattery.Count > 0)
        {
            causes.Add(new(HeldBattery, "Waiting for mains power", CauseCategory.Failure, true,
                "The agent installs Windows updates, feature upgrades and repairs only on mains power, so a laptop that is never plugged in is never updated.",
                "Kintsugi tells the person on screen to plug in. If it stays on battery for days, ask them to leave it plugged in and switched on.",
                onBattery));
        }

        if (lowDisk.Count > 0)
        {
            causes.Add(new(HeldDisk, "Not enough disk space", CauseCategory.Failure, true,
                "Windows needs room on the system drive to download and install an update, so the agent does not try while there is too little.",
                "Kintsugi's disk clean-up frees Windows' own leftovers by itself when it is switched on (Patching Policy); otherwise free space on the PC. The update is retried as soon as there is room.",
                lowDisk));
        }

        if (unclaimed.Count > 0)
        {
            causes.Add(new(PatchNowUnclaimed, "Patch now not picked up", CauseCategory.Failure, true,
                "The PC checks in, but it did not take the Patch now request: the agent's work poll is stuck.",
                "Restart the Kintsugi service on the PC (Terminal: Restart-Service KintsugiAgent); if the shell does not answer, reinstall the agent.",
                unclaimed));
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
