using Kintsugi.Application.Hosts;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Autonomy;

/// <param name="State">One of <see cref="SystemUpdateStatusBuilder"/>'s state words.</param>
/// <param name="DaysBehind">Whole days an update has been waiting, for a device that is due soon or behind. Null otherwise.</param>
public record SystemUpdateDeviceDto(Guid HostId, string Hostname, bool Online, string State, string Reason, int? DaysBehind, string NextStep);

/// <summary>
/// Where the Macs, or the Linux machines, stand on operating system updates, the same card as the Windows one. There is no
/// newest-update table for these, so the rule is the agent's own: the host's update check found something pending, and for how
/// long (<see cref="Host.OperatingSystemUpdateAvailableSinceUtc"/>). The counts are for devices that are online now.
/// </summary>
/// <param name="System">"macOS" or "Linux".</param>
/// <param name="UpdatedLast24Hours">Devices of this system (online or not) that installed an operating system update in the last 24 hours.</param>
/// <param name="DueSoon">An update is waiting, and has been for less than <paramref name="GraceHours"/>.</param>
/// <param name="Behind">An update has been waiting for <paramref name="GraceHours"/> or more.</param>
/// <param name="CannotTell">The agent has not reported an update check yet.</param>
/// <param name="OfflineBehind">Devices that are not online and have an update waiting.</param>
/// <param name="DevicesTotal">Devices that are not current, online or not. <paramref name="Devices"/> shows the first rows.</param>
public record SystemUpdateStatusDto(
    string System,
    DateTimeOffset AsOfUtc,
    int OnlineDevices,
    int Current,
    int UpdateFailed,
    int UpdatedLast24Hours,
    int DueSoon,
    int Behind,
    int RestartPending,
    int CannotTell,
    int OfflineBehind,
    int GraceHours,
    int DevicesTotal,
    IReadOnlyList<SystemUpdateDeviceDto> Devices);

/// <summary>Pure, so the rules are tested without a database.</summary>
public static class SystemUpdateStatusBuilder
{
    public const string StateCurrent = "current";
    public const string StateDueSoon = "due-soon";
    public const string StateUpdateFailed = "update-failed";
    public const string StateBehind = "behind";
    public const string StateRestartPending = "restart-pending";
    public const string StateCannotTell = "cannot-tell";

    /// <summary>The compliance line from the patching timeline: a report goes out 24 hours after the update appears.</summary>
    public const int GraceHours = 24;

    public const int RowsShown = 200;

    /// <summary>The system names this card knows, as <see cref="PlatformBucket"/> spells them.</summary>
    public static bool IsKnownSystem(string? system) => system is PlatformBucket.MacOs or PlatformBucket.Linux;

    /// <param name="system"><see cref="PlatformBucket.MacOs"/> or <see cref="PlatformBucket.Linux"/>.</param>
    /// <param name="failingHosts">Hosts with an open operating system update failure.</param>
    /// <param name="updatedLast24Hours">Hosts of any kind that installed an operating system update in the last 24 hours; only this system's are counted.</param>
    public static SystemUpdateStatusDto Build(
        string system, IReadOnlyList<Host> hosts, DateTimeOffset now,
        IReadOnlySet<Guid>? failingHosts = null, IReadOnlySet<Guid>? updatedLast24Hours = null)
    {
        failingHosts ??= new HashSet<Guid>();
        updatedLast24Hours ??= new HashSet<Guid>();
        var grace = TimeSpan.FromHours(GraceHours);
        var rows = new List<(Host Host, bool Online, string State, string Reason, int? DaysBehind)>();
        foreach (var host in FleetFigures.EndUserDevices(hosts))
        {
            if (PlatformBucket.From(host.OperatingSystem) != system || host.StatusAt(now) == HostStatus.Decommissioned)
            {
                continue;
            }

            var waiting = host.OperatingSystemUpdateAvailableSinceUtc is { } since ? now - since : TimeSpan.Zero;
            var (state, reason) = host.OperatingSystemUpdateAvailable switch
            {
                null => (StateCannotTell, "The agent has not reported an update check yet."),
                false => (StateCurrent, "No update is waiting."),
                true when waiting >= grace => (StateBehind, $"An update has been waiting for {(int)waiting.TotalHours} hours."),
                true => (StateDueSoon, "An update is waiting, inside the first 24 hours."),
            };
            // A restart waits behind an update that is already installed, so it is the more useful thing to say.
            if (state != StateCannotTell && host.RestartRequiredSinceUtc is not null)
            {
                state = StateRestartPending;
                reason = "An update is installed and the device is waiting for a restart.";
            }

            // A failure will not fix itself, so it outranks a plain wait.
            if (state is StateDueSoon or StateBehind or StateRestartPending && failingHosts.Contains(host.Id))
            {
                state = StateUpdateFailed;
                reason = "The update failed and the failure is still open.";
            }

            int? daysBehind = state is StateDueSoon or StateBehind && host.OperatingSystemUpdateAvailableSinceUtc is not null
                ? (int)waiting.TotalDays
                : null;
            rows.Add((host, host.StatusAt(now) == HostStatus.Online, state, reason, daysBehind));
        }

        var online = rows.Where(r => r.Online).ToList();
        int Count(string state) => online.Count(r => r.State == state);
        var behindStates = new[] { StateDueSoon, StateBehind, StateRestartPending, StateUpdateFailed };

        var notCurrent = rows
            .Where(r => r.State != StateCurrent)
            .OrderByDescending(r => r.Online)
            .ThenBy(r => Array.IndexOf([StateUpdateFailed, StateBehind, StateRestartPending, StateDueSoon, StateCannotTell], r.State))
            .ThenBy(r => r.Host.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new SystemUpdateStatusDto(
            system, now,
            online.Count,
            Count(StateCurrent), Count(StateUpdateFailed), rows.Count(r => updatedLast24Hours.Contains(r.Host.Id)),
            Count(StateDueSoon), Count(StateBehind), Count(StateRestartPending), Count(StateCannotTell),
            rows.Count(r => !r.Online && behindStates.Contains(r.State)),
            GraceHours,
            notCurrent.Count,
            notCurrent.Take(RowsShown)
                .Select(r => new SystemUpdateDeviceDto(r.Host.Id, r.Host.Hostname, r.Online, r.State, r.Reason, r.DaysBehind, NextStep(r.State, r.Online)))
                .ToList());
    }

    /// <summary>What to do about a device in this state. An offline device can do nothing until it connects, so that comes first.</summary>
    public static string NextStep(string state, bool online) =>
        !online && state != StateCurrent ? "Offline. It cannot update until it connects. If it stays away, contact the person or replace it." :
        state switch
        {
            StateUpdateFailed => "The update failed. Open Failed Updates to fix the cause, then Patch now.",
            StateBehind => "Past the first 24 hours and nothing has gone wrong yet. Patch now.",
            StateRestartPending => "Installed, waiting for a restart. The restart policy forces it; or ask the person to restart.",
            StateDueSoon => "Inside the first 24 hours. It installs on its own schedule; Patch now to speed it up.",
            _ => "Kintsugi has no update check from this device yet. Check that the agent is running and reports it.",
        };
}
