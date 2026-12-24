using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Autonomy;

/// <param name="State">One of <see cref="WindowsUpdateStatusBuilder"/>'s state words.</param>
/// <param name="DaysBehind">Days since the newest update came out, for a device that is still below it. Null otherwise.</param>
/// <param name="NextStep">What an administrator can do about it, in plain words.</param>
public record WindowsUpdateDeviceDto(Guid HostId, string Hostname, bool Online, string State, string Reason, int? DaysBehind, string NextStep);

/// <summary>
/// Where the Windows PCs stand against the newest monthly update. The counts are for PCs that are online now, the
/// ones Kintsugi can reach; <paramref name="OfflineBehind"/> says how many that are not online are behind, so a gap is
/// not hidden by being away.
/// </summary>
/// <param name="LatestReleaseUtc">When the newest update in the baseline table came out. Null when there is none.</param>
/// <param name="Current">Online PCs at or above the newest update.</param>
/// <param name="UpdateFailed">Below it, and the update has failed on the PC and the failure is still open.</param>
/// <param name="UpdatedLast24Hours">Windows PCs (online or not) that installed an operating system update in the last 24 hours. Macs, Linux machines and servers are not counted.</param>
/// <param name="DueSoon">Below it, still inside the grace days.</param>
/// <param name="Behind">Below it, past the grace days (or its scan hides the update).</param>
/// <param name="RestartPending">Below it, and Windows is waiting for a restart.</param>
/// <param name="OldBuild">On a Windows build Microsoft no longer services.</param>
/// <param name="CannotTell">No build revision, no baseline for the build, or the baseline is too old to judge by.</param>
/// <param name="DevicesTotal">Devices that are not current, online or not. <paramref name="Devices"/> shows the first rows.</param>
public record WindowsUpdateStatusDto(
    DateTimeOffset AsOfUtc,
    DateTimeOffset? LatestReleaseUtc,
    int DaysSinceRelease,
    int OnlinePcs,
    int Current,
    int UpdateFailed,
    int UpdatedLast24Hours,
    int DueSoon,
    int Behind,
    int RestartPending,
    int OldBuild,
    int CannotTell,
    int OfflineBehind,
    int GraceDays,
    int DevicesTotal,
    IReadOnlyList<WindowsUpdateDeviceDto> Devices);

/// <summary>Pure, so the rules are tested without a database. Reads the same verdict as the Hosts list.</summary>
public static class WindowsUpdateStatusBuilder
{
    public const string StateCurrent = "current";
    public const string StateDueSoon = "due-soon";
    public const string StateUpdateFailed = "update-failed";
    public const string StateBehind = "behind";
    public const string StateRestartPending = "restart-pending";
    public const string StateOldBuild = "old-build";
    public const string StateCannotTell = "cannot-tell";

    public const int RowsShown = 200;

    /// <param name="failingHosts">Hosts with an open operating system update failure.</param>
    /// <param name="updatedLast24Hours">Hosts of any kind that installed an operating system update in the last 24 hours; only the Windows PCs among them are counted.</param>
    public static WindowsUpdateStatusDto Build(
        IReadOnlyList<Host> hosts, IReadOnlyList<WindowsPatchBaseline> baselines, DateTimeOffset now,
        IReadOnlySet<Guid>? failingHosts = null, IReadOnlySet<Guid>? updatedLast24Hours = null)
    {
        failingHosts ??= new HashSet<Guid>();
        updatedLast24Hours ??= new HashSet<Guid>();
        var rows = new List<(Host Host, bool Online, string State, string Reason)>();
        foreach (var host in FleetFigures.EndUserDevices(hosts))
        {
            if (host.StatusAt(now) == HostStatus.Decommissioned)
            {
                continue;
            }

            var verdict = WindowsPatchCompliance.Of(
                host.OperatingSystem, host.OperatingSystemVersionId, host.LastSeenUtc, baselines, now,
                host.RestartRequiredSinceUtc is not null, host.WuScanUpdatesFound, host.WuScanAtUtc);
            if (verdict is not { } v)
            {
                continue; // not Windows
            }

            var state = v.State switch
            {
                WindowsPatchCompliance.Compliant => StateCurrent,
                WindowsPatchCompliance.Due => StateDueSoon,
                WindowsPatchCompliance.NonCompliant or WindowsPatchCompliance.DetectionMismatch => StateBehind,
                WindowsPatchCompliance.RebootRequired => StateRestartPending,
                WindowsPatchCompliance.UnsupportedOs => StateOldBuild,
                _ => StateCannotTell,
            };
            // A failure is the most useful thing to say about a PC that is below the newest update: it will not fix itself.
            if (state is StateDueSoon or StateBehind or StateRestartPending && failingHosts.Contains(host.Id))
            {
                state = StateUpdateFailed;
            }

            rows.Add((host, host.StatusAt(now) == HostStatus.Online, state, v.Reason));
        }

        var latest = baselines.Count == 0 ? (DateTimeOffset?)null : baselines.Max(b => b.EffectiveFromUtc);
        var daysSince = latest is { } l ? Math.Max(0, (int)(now - l).TotalDays) : 0;
        var online = rows.Where(r => r.Online).ToList();
        int Count(string state) => online.Count(r => r.State == state);

        // A device only has "days behind" when an update is out that it does not run: current and old-build are not that.
        int? DaysBehind(string state) => state is StateDueSoon or StateBehind or StateRestartPending or StateUpdateFailed ? daysSince : null;
        var behindStates = new[] { StateDueSoon, StateBehind, StateRestartPending, StateOldBuild, StateUpdateFailed };

        var notCurrent = rows
            .Where(r => r.State != StateCurrent)
            .OrderByDescending(r => r.Online)
            .ThenBy(r => Array.IndexOf([StateUpdateFailed, StateBehind, StateRestartPending, StateOldBuild, StateDueSoon, StateCannotTell], r.State))
            .ThenBy(r => r.Host.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new WindowsUpdateStatusDto(
            now, latest, daysSince,
            online.Count,
            Count(StateCurrent), Count(StateUpdateFailed), rows.Count(r => updatedLast24Hours.Contains(r.Host.Id)), Count(StateDueSoon), Count(StateBehind), Count(StateRestartPending), Count(StateOldBuild), Count(StateCannotTell),
            rows.Count(r => !r.Online && behindStates.Contains(r.State)),
            WindowsPatchBaseline.DefaultGraceDays,
            notCurrent.Count,
            notCurrent.Take(RowsShown)
                .Select(r => new WindowsUpdateDeviceDto(r.Host.Id, r.Host.Hostname, r.Online, r.State, r.Reason, DaysBehind(r.State), NextStep(r.State, r.Online)))
                .ToList());
    }

    /// <summary>What to do about a PC in this state. An offline PC can do nothing until it connects, so that comes first.</summary>
    public static string NextStep(string state, bool online) =>
        !online && state != StateCurrent ? "Offline. It cannot update until it connects. If it stays away, contact the person or replace it." :
        state switch
        {
            StateUpdateFailed => "The update failed. Open Failed Updates to fix the cause, then Patch now.",
            StateBehind => "Past the grace days and nothing has gone wrong yet. Patch now.",
            StateRestartPending => "Installed, waiting for a restart. The restart policy forces it; or ask the person to restart.",
            StateDueSoon => "Inside the grace days. It installs on its own schedule; Patch now to speed it up.",
            StateOldBuild => "Windows is out of support. It needs a feature upgrade or a replacement PC.",
            _ => "Kintsugi cannot read its Windows build. Check that the agent reports it.",
        };
}
