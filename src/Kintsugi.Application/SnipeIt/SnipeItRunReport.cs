using System.Text.Json;
using Kintsugi.Application.SnipeIt.Commands.SyncSnipeItAssets;

namespace Kintsugi.Application.SnipeIt;

/// <summary>
/// What one Snipe-IT sync run did, or in a dry run would have done. Stored as JSON on
/// <c>SnipeItSettings.LastRunJson</c> and returned whole by <c>GET /api/admin/snipe-it-settings</c>, so the settings page
/// can show the plan beside what NinjaOne wrote. Mirrored by hand in <c>web/lib/data/models/snipe_it_mapper.dart</c>.
/// </summary>
/// <param name="DryRun">True when nothing was written: <see cref="Updated"/> is what a real run would have done.</param>
/// <param name="Succeeded">False when the run stopped before its writes: the whole read failed, or the breaker
/// tripped. <see cref="Error"/> says why.</param>
/// <param name="Hosts">Windows hosts in scope: not removed, with a hardware inventory.</param>
/// <param name="Matched">Hosts whose serial is on exactly one Snipe asset.</param>
/// <param name="NotInSnipe">How many hosts' serials are on no Snipe asset (IP-1138). The sync never creates a PC, so these
/// wait for a technician to record them with their sticker tag; <paramref name="NotInSnipeHosts"/> lists them, capped.</param>
/// <param name="Skipped">Hosts left alone, each with the reason.</param>
/// <param name="Failures">Writes that failed or did not read back as written.</param>
/// <param name="Warnings">Things the run could not do for a host it otherwise updated (a model it could not create).</param>
/// <param name="Plan">Per asset, what was (or would be) written, old value to new. Capped at
/// <see cref="SnipeItSync.MaxPlanEntries"/>; <paramref name="PlanTruncated"/> says when it was cut. Monitors are in it
/// too, as <c>Kind</c> <c>monitor</c>.</param>
/// <param name="StatusCounts">How many matched PCs sit on each Snipe-IT status label, so an administrator can see what the
/// labels hold before deciding which ones mean "remove from Kintsugi".</param>
/// <param name="StatusHosts">The PCs whose status label is of any type but deployable (retired, lost, pending disposal,
/// defective, pending wipe...), capped. Includes a PC whose only asset is archived (Retired - Disposed), which Snipe's
/// default list never returns. Read only: the sync removes nothing because of it.</param>
/// <param name="Monitors">The monitor half (IP-1137): which PCs were in an office and what it did to their monitors.
/// <see cref="Matched"/>, <see cref="NotInSnipe"/>, <see cref="Updated"/> and <see cref="Unchanged"/> count PCs only;
/// <see cref="Failed"/> and the breaker count both.</param>
public sealed record SnipeItRunReport(
    DateTimeOffset AtUtc,
    bool DryRun,
    bool Succeeded,
    string? Error,
    int Hosts,
    int Matched,
    int NotInSnipe,
    int Updated,
    int Unchanged,
    int Failed,
    SnipeItBreakerVerdict? Breaker,
    IReadOnlyList<SnipeItSkip> Skipped,
    IReadOnlyList<string> Failures,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<SnipeItPlannedAsset> Plan,
    bool PlanTruncated,
    SnipeItMonitorSummary? Monitors = null,
    IReadOnlyList<SnipeItNotInSnipe>? NotInSnipeHosts = null,
    IReadOnlyDictionary<string, int>? StatusCounts = null,
    IReadOnlyList<SnipeItHostStatus>? StatusHosts = null)
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static SnipeItRunReport? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SnipeItRunReport>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static SnipeItRunReport Failure(DateTimeOffset at, bool dryRun, string error, int hosts = 0) =>
        new(at, dryRun, false, error, hosts, 0, 0, 0, 0, 0, null, [], [], [], [], false);
}

/// <summary>A host, or one of its monitors (<see cref="Kind"/> <c>monitor</c>, <see cref="Serial"/> the monitor's), the run
/// left alone, and why.</summary>
public sealed record SnipeItSkip(string Hostname, string Serial, string Reason, string Kind = SnipeItSync.PcKind);

/// <summary>A Windows PC whose serial is on no Snipe-IT asset (IP-1138): listed so a technician can record it with its
/// sticker tag, never created by the sync. <see cref="LastSeenUtc"/> is its last check-in.</summary>
public sealed record SnipeItNotInSnipe(string Hostname, string Serial, DateTimeOffset? LastSeenUtc);

/// <summary>A matched PC and the Snipe-IT status label its asset carries, with that label's type. <see cref="LastSeenUtc"/> is
/// its last check-in: a PC marked finished that still checks in is the one to look at.</summary>
public sealed record SnipeItHostStatus(string Hostname, string Serial, string Status, string? StatusType, DateTimeOffset? LastSeenUtc);

/// <summary>The monitor half of a run (IP-1137). In a dry run the created, updated and checked-out counts are what a real
/// run would do.</summary>
/// <param name="Note">Why no monitor was looked at, when none was: monitors are not configured, or no office internet
/// addresses are saved.</param>
/// <param name="HostsInOffice">PCs the server placed in an office this run.</param>
/// <param name="HostsNotInOffice">PCs not in an office, whose monitors were left alone.</param>
/// <param name="Monitors">Monitors reported by PCs in an office, counted once each by serial.</param>
public sealed record SnipeItMonitorSummary(
    string? Note,
    int HostsInOffice,
    int HostsNotInOffice,
    int Monitors,
    int Matched,
    int Created,
    int Updated,
    int CheckedOut,
    int Unchanged);

/// <summary>The change breaker's verdict (<c>SnipeItSync.Trips</c>). <see cref="Changed"/> counts matched assets with a
/// change to anything but last synced, <see cref="Creating"/> the monitor assets the run would create (never a PC's); it trips past
/// <see cref="LimitPercent"/> of <see cref="Matched"/> or of <see cref="Hosts"/> respectively, or on any create when
/// nothing matched.</summary>
public sealed record SnipeItBreakerVerdict(
    int Changed, int Matched, int LimitPercent, bool Tripped, bool Overridden, int Creating = 0, int Hosts = 0);

/// <summary>One asset in the plan: an <c>update</c> of asset <see cref="AssetId"/>, or a <c>create</c> (monitors only). A monitor's
/// (<see cref="Kind"/> <c>monitor</c>) carries the monitor's serial and the hostname of the PC it was seen on.</summary>
public sealed record SnipeItPlannedAsset(
    string Hostname, string Serial, int? AssetId, string Action, IReadOnlyList<SnipeItFieldChange> Changes, string Kind = SnipeItSync.PcKind);

/// <summary>One field: its label, what Snipe holds and what the run writes.</summary>
public sealed record SnipeItFieldChange(string Field, string? Old, string? New);

/// <summary>What the background sync is doing right now. In memory, like <c>VantaSyncStatusDto</c>; the last run's
/// outcome is on the settings, so it survives a restart.</summary>
public sealed record SnipeItSyncStatusDto(bool Running, DateTimeOffset? StartedUtc, DateTimeOffset? CompletedUtc, string? Message);
