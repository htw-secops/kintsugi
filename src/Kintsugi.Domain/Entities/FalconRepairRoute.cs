using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>Where a CrowdStrike repair route is (IP-1342). The order is the order a route goes in; <see cref="Failed"/> is
/// reachable from every other state.</summary>
public enum FalconRepairRouteState
{
    /// <summary>An administrator clicked. Nothing has been changed in Falcon yet.</summary>
    Requested,

    /// <summary>The temporary host group and sensor update policy exist and the host is in the group.</summary>
    Unprotected,

    /// <summary>Falcon reports the temporary policy applied to the device, or uninstall protection disabled.</summary>
    ProtectionOff,

    /// <summary>The agent ran Falcon's own uninstaller and Falcon is gone from the PC.</summary>
    Uninstalled,

    /// <summary>The repair install is armed again and running; waiting for the PC's restart that settles it.</summary>
    Repairing,

    /// <summary>The repair install has finished, success or not, and Falcon's reinstall job is queued or running.</summary>
    Reinstalling,

    /// <summary>The Hosts API found the host's new Falcon device.</summary>
    Verified,

    /// <summary>The temporary policy and group are deleted. The end of a route that worked.</summary>
    CleanedUp,

    /// <summary>Stopped, with <see cref="FalconRepairRoute.LastError"/> saying why. The clean-up still runs, and the reinstall
    /// still runs when Falcon had already been uninstalled; the route is closed only once <see cref="FalconRepairRoute.CleanupDone"/>.</summary>
    Failed,
}

/// <summary>
/// One administrator-clicked run of "remove CrowdStrike for the repair" on one PC: a temporary static host group holding only
/// that host, a temporary Windows sensor update policy with uninstall protection off assigned to it, Falcon's own uninstaller
/// run by the agent, the repair install again, Kintsugi's own security-agent install putting Falcon back, and the clean-up.
/// Never started by anything but a click (Shane, 22 Dec 2026: "per pc click").
/// </summary>
/// <remarks>
/// <b>Kintsugi may change only the Falcon objects it made.</b> <see cref="GroupId"/> and <see cref="PolicyId"/> are the only
/// Falcon objects the route edits or deletes, and they are set only from what Falcon answered to the create call
/// (<see cref="RecordObjects"/>). The names are fixed by <see cref="GroupName"/> and <see cref="PolicyName"/>, which the
/// Falcon client checks again before it deletes anything.
/// </remarks>
public class FalconRepairRoute : BaseEntity
{
    public const int MaxErrorLength = 1000;
    public const int MaxRequestedByLength = 255;

    /// <summary>How many routes may be open across the fleet. Each holds a policy and a group in Falcon.</summary>
    public const int MaxOpenFleetWide = 3;

    /// <summary>How long Falcon may take to report the temporary policy applied.</summary>
    public static readonly TimeSpan ProtectionOffWithin = TimeSpan.FromHours(1);

    /// <summary>How long after protection is off the PC may take to run the uninstall (it may be switched off).</summary>
    public static readonly TimeSpan UninstallWithin = TimeSpan.FromHours(24);

    /// <summary>How long Falcon's reinstall may take to be verified, once the repair has finished.</summary>
    public static readonly TimeSpan ReinstallWithin = TimeSpan.FromDays(3);

    /// <summary>How long the repair install may take, counted from the uninstall.</summary>
    public static readonly TimeSpan RepairWithin = TimeSpan.FromDays(3);

    /// <summary>How long a route may sit in <see cref="FalconRepairRouteState.Requested"/> while Falcon calls fail for a passing reason. Past it the
    /// route fails and cleans up: the temporary policy may already be live (IP-1342 review).</summary>
    public static readonly TimeSpan RequestedWithin = TimeSpan.FromMinutes(30);

    /// <summary>How long after a PC claimed the uninstall request a "Falcon is ok" report still proves nothing: the uninstaller may still be running
    /// (the agent gives it 15 minutes) and the agent's security check is cached.</summary>
    public static readonly TimeSpan UninstallSettleGrace = TimeSpan.FromMinutes(20);

    /// <summary>How long a failed route that cannot tell whether Falcon was removed waits for a report before it alerts (and keeps waiting).</summary>
    public static readonly TimeSpan UnknownUninstallAlertAfter = TimeSpan.FromHours(24);

    /// <summary>How often a PC still without CrowdStrike after a failed route is alerted about.</summary>
    public static readonly TimeSpan ReinstallAlertEvery = TimeSpan.FromHours(24);

    public Guid HostId { get; private set; }
    public FalconRepairRouteState State { get; private set; }
    public string? GroupId { get; private set; }
    public string? PolicyId { get; private set; }
    public string? FalconDeviceIdBefore { get; private set; }
    public string? SensorVersionBefore { get; private set; }
    public string RequestedBy { get; private set; } = default!;
    public DateTimeOffset RequestedAtUtc { get; private set; }
    public DateTimeOffset StateChangedAtUtc { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>When the protection-off state was reached; the uninstall wait counts from here.</summary>
    public DateTimeOffset? ProtectionOffUtc { get; private set; }

    /// <summary>The log collection that carried the <c>falcon-uninstall</c> action.</summary>
    public Guid? UninstallCollectionId { get; private set; }

    /// <summary>When the agent reported Falcon uninstalled. Not null means Falcon must be put back, whatever happens next.</summary>
    public DateTimeOffset? UninstalledUtc { get; private set; }

    /// <summary>The security-agent install job that puts Falcon back, once queued.</summary>
    public Guid? ReinstallJobId { get; private set; }

    /// <summary>The state the route was in when it failed.</summary>
    public FalconRepairRouteState? FailedFrom { get; private set; }

    /// <summary>True once the Falcon objects this route made are deleted (or it made none).</summary>
    public bool CleanupDone { get; private set; }

    /// <summary>True once nothing is left to put back: Falcon was never taken off, or the reinstall job is Verified, or Falcon reported
    /// ok again after the uninstall. A failed route stays open until this and <see cref="CleanupDone"/> are both true, so a PC without
    /// CrowdStrike is never lost track of (IP-1342 review).</summary>
    public bool ReinstallDone { get; private set; }

    /// <summary>When the reinstall job was queued; its time limit counts from here.</summary>
    public DateTimeOffset? ReinstallQueuedUtc { get; private set; }

    /// <summary>When a PC first took the uninstall request, in the PC's own time as the log collection recorded it. From then on Falcon may have been removed
    /// whatever answer arrives, so a failed route is not closed until a report newer than this says whether (IP-1342 third review).</summary>
    public DateTimeOffset? UninstallClaimedUtc { get; private set; }

    /// <summary>Who closed the route by hand while CrowdStrike was still not verified back (<see cref="CloseByAdmin"/>), and when. Null for every route that ended by itself.</summary>
    public string? ClosedBy { get; private set; }

    public DateTimeOffset? ClosedAtUtc { get; private set; }

    /// <summary>When the people were last told that Falcon is still not back.</summary>
    public DateTimeOffset? ReinstallAlertedUtc { get; private set; }

    private FalconRepairRoute()
    {
    }

    public static string GroupName(Guid routeId) => $"Kintsugi repair {routeId:D} temporary";

    public static string PolicyName(Guid routeId) => $"Kintsugi repair {routeId:D} temporary";

    public static FalconRepairRoute Request(Guid hostId, string requestedBy, string falconDeviceId, string? sensorVersion, DateTimeOffset now)
    {
        if (hostId == Guid.Empty || string.IsNullOrWhiteSpace(requestedBy) || string.IsNullOrWhiteSpace(falconDeviceId))
        {
            throw new DomainException("A repair route needs a host, who asked and the host's Falcon device.");
        }

        return new FalconRepairRoute
        {
            HostId = hostId,
            RequestedBy = requestedBy.Length > MaxRequestedByLength ? requestedBy[..MaxRequestedByLength] : requestedBy,
            FalconDeviceIdBefore = falconDeviceId,
            SensorVersionBefore = string.IsNullOrWhiteSpace(sensorVersion) ? null : sensorVersion,
            State = FalconRepairRouteState.Requested,
            RequestedAtUtc = now,
            StateChangedAtUtc = now,
        };
    }

    /// <summary>Open means it still holds, or may still hold, something in Falcon or on the PC. The same rule is
    /// <see cref="OpenExpression"/>, which the database runs and the unique index on the host is filtered by.</summary>
    public bool IsOpen => State != FalconRepairRouteState.CleanedUp && !(State == FalconRepairRouteState.Failed && CleanupDone && ReinstallDone);

    /// <summary><see cref="IsOpen"/> as something EF can translate. Keep it in step with the filter of the unique index in
    /// <c>FalconRepairRouteConfiguration</c>.</summary>
    public static readonly System.Linq.Expressions.Expression<Func<FalconRepairRoute, bool>> OpenExpression =
        r => r.State != FalconRepairRouteState.CleanedUp && !(r.State == FalconRepairRouteState.Failed && r.CleanupDone && r.ReinstallDone);

    /// <summary>Whether the route has taken Falcon off the PC without it being put back and verified.</summary>
    public bool FalconIsOff => UninstalledUtc is not null && State is not (FalconRepairRouteState.Verified or FalconRepairRouteState.CleanedUp);

    /// <summary>Stores the ids Falcon answered with. The only way <see cref="GroupId"/> or <see cref="PolicyId"/> is set.</summary>
    public void RecordObjects(string? groupId, string? policyId)
    {
        GroupId = groupId ?? GroupId;
        PolicyId = policyId ?? PolicyId;
        MarkUpdated();
    }

    public void MoveTo(FalconRepairRouteState next, DateTimeOffset now)
    {
        if (!Allowed(State, next))
        {
            throw new DomainException($"A repair route cannot go from {State} to {next}.");
        }

        State = next;
        StateChangedAtUtc = now;
        LastError = null;
        if (next == FalconRepairRouteState.ProtectionOff)
        {
            ProtectionOffUtc = now;
        }

        if (next == FalconRepairRouteState.Uninstalled)
        {
            UninstalledUtc = now;
        }

        MarkUpdated();
    }

    private static bool Allowed(FalconRepairRouteState from, FalconRepairRouteState to) =>
        to != FalconRepairRouteState.Failed
            ? (int)to == (int)from + 1 && from != FalconRepairRouteState.Failed
            : from != FalconRepairRouteState.Failed && from != FalconRepairRouteState.CleanedUp;

    /// <summary>Stops the route. Always allowed from an open state; the clean-up and any reinstall still run.</summary>
    public void Fail(string error, DateTimeOffset now)
    {
        if (State is FalconRepairRouteState.Failed or FalconRepairRouteState.CleanedUp)
        {
            return;
        }

        FailedFrom = State;
        State = FalconRepairRouteState.Failed;
        StateChangedAtUtc = now;
        LastError = Cut(error);
        MarkUpdated();
    }

    /// <summary>A problem to show and retry; the state does not change.</summary>
    public void NoteProblem(string error)
    {
        // A failed route's first sentence is why it failed; a later problem (a clean-up Falcon refuses) is added after it, never over it.
        LastError = State == FalconRepairRouteState.Failed && LastError is { } why
            ? Cut($"{why.Split(" | ")[0]} | {error}")
            : Cut(error);
        MarkUpdated();
    }

    /// <summary>Keeps the first time a PC claimed an uninstall request. Later claims (a request sent again) do not move it.</summary>
    public void RecordUninstallClaimed(DateTimeOffset? claimedUtc)
    {
        if (claimedUtc is { } claimed && UninstallClaimedUtc is null)
        {
            UninstallClaimedUtc = claimed;
            MarkUpdated();
        }
    }

    public void RecordUninstallCollection(Guid collectionId)
    {
        UninstallCollectionId = collectionId;
        MarkUpdated();
    }

    /// <summary>The collection was never answered or the agent held the step back (<c>deferred</c>): ask again, inside the 24 hours.</summary>
    public void ForgetUninstallCollection()
    {
        UninstallCollectionId = null;
        MarkUpdated();
    }

    public void RecordReinstallJob(Guid jobId)
    {
        ReinstallJobId = jobId;
        MarkUpdated();
    }

    public void MarkCleanupDone()
    {
        CleanupDone = true;
        MarkUpdated();
    }

    /// <summary>A failed route whose clean-up is done but whose PC will not get CrowdStrike back (retired, stolen, gone for good) cannot close by itself.
    /// An administrator closes it: it stops holding a fleet slot and stops blocking the host's removal. Recorded, so the PC that may still be
    /// without CrowdStrike is not forgotten (IP-1342 re-review).</summary>
    public bool CanBeClosedByAdmin => State == FalconRepairRouteState.Failed && CleanupDone && !ReinstallDone;

    public void CloseByAdmin(string who, DateTimeOffset now)
    {
        if (!CanBeClosedByAdmin)
        {
            throw new DomainException("Only a failed route whose clean-up is finished, and whose CrowdStrike is not yet back, can be closed by hand.");
        }

        ClosedBy = who.Length > MaxRequestedByLength ? who[..MaxRequestedByLength] : who;
        ClosedAtUtc = now;
        ReinstallDone = true;
        MarkUpdated();
    }

    public void MarkReinstallDone()
    {
        ReinstallDone = true;
        MarkUpdated();
    }

    public void RecordReinstallQueued(DateTimeOffset now)
    {
        ReinstallQueuedUtc = now;
        MarkUpdated();
    }

    public void NoteReinstallAlert(DateTimeOffset now)
    {
        ReinstallAlertedUtc = now;
        MarkUpdated();
    }

    /// <summary>The agent turned out to have run the uninstall after the route had already failed: Falcon is off, and must go back.</summary>
    public void RecordUninstalledAfterFailure(DateTimeOffset now)
    {
        UninstalledUtc ??= now;
        MarkUpdated();
    }

    private static string Cut(string text) => text.Length > MaxErrorLength ? text[..MaxErrorLength] : text;
}
