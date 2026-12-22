using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.DeviceReport;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.LogCollections;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using State = Kintsugi.Domain.Entities.FalconRepairRouteState;

namespace Kintsugi.Application.FalconRepair;

/// <summary>What one pass did, for the service's log. Names no secret.</summary>
public record FalconRepairRouteRunResult(int Advanced, IReadOnlyList<string> Notes);

/// <summary>
/// Moves every open CrowdStrike repair route one step along (<see cref="FalconRepairRoute"/>), run every two minutes. A pass
/// does the next thing a route is waiting for and saves; a Falcon call that fails for a passing reason leaves the route where it
/// was with the reason in <c>LastError</c>, and the pass tries again. The limits are the route's own constants.
/// </summary>
/// <remarks>
/// Failing a route never skips its clean-up, and never skips the reinstall when Falcon had already been uninstalled: a PC must not
/// be left without CrowdStrike because the route gave up. The only Falcon objects touched are the two ids the route stored.
/// </remarks>
public record AdvanceFalconRepairRoutesCommand : IRequest<FalconRepairRouteRunResult>;

/// <summary>What the agent's <c>falcon-uninstall</c> answers mean to a route. Mirrored by hand with <c>falcon_uninstall::run</c>.</summary>
public static class FalconUninstallAnswers
{
    /// <summary>The agent's detail when it finds no Falcon on the PC (<c>falcon_uninstall.rs</c>).</summary>
    public const string NotInstalledText = "CrowdStrike Falcon is not installed on this PC";

    /// <summary>
    /// "Not installed", asked after the route has asked once, means the first run removed Falcon and its answer never arrived (removing
    /// the sensor can drop the network, or the 2 h collecting time passed): the PC was a Falcon PC when the route started, so the route
    /// counts it as uninstalled and puts it back, rather than failing with nothing owed and nothing queued (IP-1342 re-review).
    /// </summary>
    public static bool IsNotInstalled(HardwareAction? result) =>
        result is { Outcome: "skipped" } && result.Detail?.Contains(NotInstalledText, StringComparison.OrdinalIgnoreCase) == true;

    public static bool RemovedFalcon(HardwareAction? result) => result?.Outcome == "done" || IsNotInstalled(result);
}

public class AdvanceFalconRepairRoutesCommandHandler : IRequestHandler<AdvanceFalconRepairRoutesCommand, FalconRepairRouteRunResult>
{
    private const string UninstallAction = LogCollection.FalconUninstallAction;

    private readonly IFalconRepairRouteRepository _routes;
    private readonly IFalconRepairRouteClient _falcon;
    private readonly IHostRepository _hosts;
    private readonly ILogCollectionRepository _collections;
    private readonly ISecurityAgentInstallRepository _installs;
    private readonly ISecurityAgentRepository _agents;
    private readonly IHostEventRecorder _events;
    private readonly IDeviceInvestigationRepository _settings;
    private readonly IChatWebhookClient _chat;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public AdvanceFalconRepairRoutesCommandHandler(
        IFalconRepairRouteRepository routes, IFalconRepairRouteClient falcon, IHostRepository hosts, ILogCollectionRepository collections,
        ISecurityAgentInstallRepository installs, IHostEventRecorder events, IDeviceInvestigationRepository settings,
        IChatWebhookClient chat, IUnitOfWork unitOfWork, TimeProvider time, ISecurityAgentRepository agents)
    {
        _agents = agents;
        _routes = routes;
        _falcon = falcon;
        _hosts = hosts;
        _collections = collections;
        _installs = installs;
        _events = events;
        _settings = settings;
        _chat = chat;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task<FalconRepairRouteRunResult> Handle(AdvanceFalconRepairRoutesCommand request, CancellationToken cancellationToken)
    {
        // One pass at a time across server replicas, and never beside a click that is starting a route.
        await using var gate = await _routes.LockAsync(wait: false, cancellationToken);
        if (gate is null)
        {
            return new FalconRepairRouteRunResult(0, []);
        }

        var notes = new List<string>();
        var advanced = 0;
        // Each route on its own, read afresh by id: one route's failure, of any kind, never stops or undoes another's. What a route saved before
        // the failure stays saved (the Falcon ids are saved straight after each create), and what it had not saved is dropped.
        foreach (var id in (await _routes.GetOpenAsync(cancellationToken)).Select(r => r.Id).ToList())
        {
            // Twice at most: an administrator's cancel or close saved after this pass read the route makes the save fail (the route's xmin), and the
            // pass then reloads the route and decides again, so it can never overwrite what the administrator did.
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                var route = await _routes.GetByIdAsync(id, cancellationToken);
                if (route is null)
                {
                    break;
                }

                var before = route.State;
                var beforeError = route.LastError;
                try
                {
                    try
                    {
                        await StepAsync(route, notes, cancellationToken);
                    }
                    catch (FalconRepairFatalException ex) when (route.State == State.Requested)
                    {
                        // A missing scope, or a precedence list that is not what it must be: retrying will not fix it.
                        await FailAsync(route, ex.Message, cancellationToken);
                    }
                    catch (ExternalServiceException ex)
                    {
                        route.NoteProblem(ex.Message);
                    }

                    await _unitOfWork.SaveChangesAsync(cancellationToken);
                    if (route.State != before || route.LastError != beforeError)
                    {
                        advanced++;
                        notes.Add($"Repair route {route.Id}: {before} -> {route.State}{(route.LastError is null ? string.Empty : " (" + route.LastError + ")")}");
                    }

                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _routes.DiscardUnsavedChanges();
                    if (IsConcurrencyConflict(ex) && attempt == 1)
                    {
                        continue;
                    }

                    notes.Add($"Repair route {id} failed unexpectedly and is tried again next pass: {ex.GetType().Name}");
                    break;
                }
            }
        }

        return new FalconRepairRouteRunResult(advanced, notes);
    }

    /// <summary>EF's <c>DbUpdateConcurrencyException</c>, recognised by name because this layer does not reference EF.</summary>
    private static bool IsConcurrencyConflict(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e.GetType().Name == "DbUpdateConcurrencyException")
            {
                return true;
            }
        }

        return false;
    }

    private async Task StepAsync(FalconRepairRoute route, List<string> notes, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        switch (route.State)
        {
            case State.Requested:
                await CreateObjectsAsync(route, now, ct);
                break;
            case State.Unprotected:
                await WaitForProtectionOffAsync(route, now, ct);
                break;
            case State.ProtectionOff:
                await UninstallStepAsync(route, now, ct);
                break;
            case State.Repairing:
                await RepairStepAsync(route, now, ct);
                break;
            case State.Reinstalling:
                await ReinstallStepAsync(route, now, ct);
                break;
            case State.Verified:
                if (await CleanUpAsync(route, ct))
                {
                    await MoveAsync(route, State.CleanedUp, "Cleaned up: the temporary Falcon policy and group are deleted.", now, ct);
                }

                break;
            case State.Failed:
                await FailedStepAsync(route, now, ct);
                break;
        }
    }

    private async Task CreateObjectsAsync(FalconRepairRoute route, DateTimeOffset now, CancellationToken ct)
    {
        // Falcon calls that keep failing for a passing reason are retried, but not for ever: the temporary policy may already be live on
        // the host's group by then, and the route holds one of the fleet's three slots (IP-1342 review).
        if (now - route.StateChangedAtUtc > FalconRepairRoute.RequestedWithin)
        {
            await FailAsync(route, $"Falcon was not set up for this PC within 30 minutes{(route.LastError is null ? "." : ": " + route.LastError)}", ct);
            return;
        }

        var deviceId = route.FalconDeviceIdBefore!;
        var group = route.GroupId;
        if (group is null)
        {
            group = await _falcon.CreateStaticHostGroupAsync(FalconRepairRoute.GroupName(route.Id), ct);
            // Saved by a conditional UPDATE that checks no concurrency token, so a cancel that landed first can never lose this id; the route is
            // reloaded, and if it is no longer Requested the step stops here and the next attempt cleans up what is stored (IP-1342 fourth review).
            await _routes.SaveGroupIdAsync(route, group, ct);
            if (route.State != State.Requested)
            {
                return;
            }

            group = route.GroupId ?? group;
        }

        await _falcon.AddHostToGroupAsync(group, deviceId, ct);
        var policy = route.PolicyId;
        if (policy is null)
        {
            policy = await _falcon.CreateUninstallProtectionOffPolicyAsync(FalconRepairRoute.PolicyName(route.Id), route.SensorVersionBefore!, ct);
            await _routes.SavePolicyIdAsync(route, policy, ct);
            if (route.State != State.Requested)
            {
                return;
            }

            policy = route.PolicyId ?? policy;
        }

        await _falcon.AssignGroupToPolicyAsync(policy, group, ct);
        await _falcon.SetPolicyFirstInPrecedenceAsync(policy, ct);
        await MoveAsync(route, State.Unprotected, "Falcon: a temporary group holding only this PC and a temporary sensor update policy with uninstall protection off are in place.", now, ct);
    }

    private async Task WaitForProtectionOffAsync(FalconRepairRoute route, DateTimeOffset now, CancellationToken ct)
    {
        if (now - route.StateChangedAtUtc > FalconRepairRoute.ProtectionOffWithin)
        {
            await FailAsync(route, "Falcon did not report the temporary policy applied to this PC within an hour.", ct);
            return;
        }

        var applied = await _falcon.GetDevicePolicyAsync(route.FalconDeviceIdBefore!, ct);
        // Falcon can report applied=false while uninstall protection is already off (seen on the second PC done by hand).
        if (applied is not null
            && ((applied.Applied && applied.PolicyId == route.PolicyId) || string.Equals(applied.UninstallProtection, "DISABLED", StringComparison.OrdinalIgnoreCase)))
        {
            await MoveAsync(route, State.ProtectionOff, "Falcon reports uninstall protection off for this PC.", now, ct);
        }
    }

    private async Task UninstallStepAsync(FalconRepairRoute route, DateTimeOffset now, CancellationToken ct)
    {
        if (now - (route.ProtectionOffUtc ?? route.StateChangedAtUtc) > FalconRepairRoute.UninstallWithin)
        {
            await FailAsync(route, "The PC did not run the CrowdStrike uninstall within 24 hours (it may be switched off).", ct);
            return;
        }

        if (route.UninstallCollectionId is not { } collectionId)
        {
            var open = await _collections.GetOpenForHostAsync(route.HostId, ct);
            if (open is not null && open.IsActiveAt(now))
            {
                return; // another log collection is waiting for this PC: ours goes after it
            }

            var collection = LogCollection.Request(
                route.HostId, route.RequestedBy, 7, LogCollectionDetail.WarningsAndErrors, now, actions: [UninstallAction],
                notAfter: (route.ProtectionOffUtc ?? route.StateChangedAtUtc) + FalconRepairRoute.UninstallWithin);
            await _collections.AddAsync(collection, ct);
            route.RecordUninstallCollection(collection.Id);
            return;
        }

        var found = await _collections.GetByIdAsync(collectionId, ct);
        if (found is null)
        {
            route.ForgetUninstallCollection();
            return;
        }

        // From the moment a PC claims the request, Falcon may be gone whatever answer comes back: remembered before the request is forgotten.
        route.RecordUninstallClaimed(found.ClaimedUtc);

        switch (found.EffectiveStatusAt(now))
        {
            case LogCollectionStatus.Failed:
                route.ForgetUninstallCollection(); // asked again next pass, inside the 24 hours
                return;
            case LogCollectionStatus.Completed:
                break;
            default:
                return;
        }

        var result = HardwareFacts.Read(found.HardwareJson)?.Actions?.FirstOrDefault(a => a.Action == UninstallAction);
        if (result is null)
        {
            await FailAsync(route, "The agent answered without a CrowdStrike uninstall result; it may be too old to know the action.", ct);
        }
        else if (result.Outcome == "deferred")
        {
            route.ForgetUninstallCollection();
        }
        else if (!FalconUninstallAnswers.RemovedFalcon(result))
        {
            await FailAsync(route, $"The agent could not remove CrowdStrike ({result.Outcome}): {result.Detail}", ct);
        }
        else
        {
            await MoveAsync(route, State.Uninstalled, "CrowdStrike was uninstalled from this PC.", now, ct);
            await AlertAsync(route, "CrowdStrike was uninstalled for a repair install. Kintsugi puts it back when the repair has finished.", ct);
            await MoveAsync(route, State.Repairing, "The repair install is running again without CrowdStrike.", now, ct);
        }
    }

    private async Task RepairStepAsync(FalconRepairRoute route, DateTimeOffset now, CancellationToken ct)
    {
        var since = route.UninstalledUtc ?? route.StateChangedAtUtc;
        var host = await _hosts.GetByIdAsync(route.HostId, ct);
        // The agent says how the repair install ended (windowsUpdateState.repairInstall): repaired, or given up (rolled back, refused, no
        // medium left). Not a restart, which can come before setup has even started while it waits for mains power (IP-1342 review).
        var report = RepairInstallReport.Read(host?.WindowsUpdateStateJson);
        if (report is not null && report.EndedAfter(since))
        {
            var how = report.Outcome == RepairInstallOutcome.Repaired ? "finished" : "ended without repairing Windows";
            await MoveAsync(route, State.Reinstalling, $"The repair install {how}: CrowdStrike is being put back.", now, ct);
            return;
        }

        if (now - since > FalconRepairRoute.RepairWithin)
        {
            await FailAsync(route, "The repair install did not finish within 3 days. CrowdStrike is being put back.", ct);
        }
    }

    private async Task ReinstallStepAsync(FalconRepairRoute route, DateTimeOffset now, CancellationToken ct)
    {
        if (route.ReinstallJobId is null)
        {
            await QueueReinstallAsync(route, now, ct);
        }

        var job = await _installs.GetJobAsync(route.ReinstallJobId!.Value, ct);
        if (job is null)
        {
            await FailAsync(route, "The reinstall job is gone.", ct);
        }
        else if (job.Status == SecurityInstallStatus.Verified)
        {
            route.MarkReinstallDone();
            await MoveAsync(route, State.Verified, "CrowdStrike is back and Falcon knows this PC again.", now, ct);
            await AlertAsync(route, "CrowdStrike is back on the PC and verified.", ct);
        }
        else if (job.Status is SecurityInstallStatus.Failed or SecurityInstallStatus.PrechecksFailed)
        {
            await FailAsync(route, $"CrowdStrike's reinstall failed ({job.Reason ?? "no reason given"}).", ct);
        }
        else if (now - (route.ReinstallQueuedUtc ?? route.StateChangedAtUtc) > FalconRepairRoute.ReinstallWithin)
        {
            await FailAsync(route, "CrowdStrike was not verified back within 3 days.", ct);
        }
    }

    /// <summary>
    /// A failed route stays open until nothing is left behind: the uninstall request settled, the Falcon objects deleted, and Falcon back
    /// (or never taken off). In that order, because the policy that switches protection off must outlive an uninstall that is already running,
    /// and a request nobody has claimed is cancelled rather than left for the PC to find (IP-1342 review).
    /// </summary>
    private async Task FailedStepAsync(FalconRepairRoute route, DateTimeOffset now, CancellationToken ct)
    {
        if (!await SettleUninstallRequestAsync(route, now, ct))
        {
            return;
        }

        if (route.UninstalledUtc is not null && route.ReinstallJobId is null)
        {
            await QueueReinstallAsync(route, now, ct);
        }

        if (!route.CleanupDone && await CleanUpAsync(route, ct))
        {
            route.MarkCleanupDone();
            await _events.FalconRepairRouteAsync(route.HostId, null, "Cleaned up after the failure: the temporary Falcon policy and group are deleted.", now, ct);
        }

        if (!route.ReinstallDone)
        {
            await WatchReinstallAsync(route, now, ct);
        }
    }

    /// <summary>
    /// What to do about an uninstall request a failing route left behind. True when nothing of it is outstanding. A request no PC has taken is
    /// deleted. One a PC has taken and not finished is waited for (the route stays open: it may be removing Falcon right now). One that finished
    /// with Falcon removed is recorded, so the reinstall is queued and the people told, whatever state the route failed in.
    /// </summary>
    private async Task<bool> SettleUninstallRequestAsync(FalconRepairRoute route, DateTimeOffset now, CancellationToken ct)
    {
        if (route.UninstallCollectionId is not { } id)
        {
            return true;
        }

        var collection = await _collections.GetByIdAsync(id, ct);
        if (collection is null)
        {
            route.ForgetUninstallCollection();
            return true;
        }

        route.RecordUninstallClaimed(collection.ClaimedUtc);
        switch (collection.EffectiveStatusAt(now))
        {
            case LogCollectionStatus.Requested:
                // Conditional on it still being unclaimed: a PC that claims it between the read above and this delete runs the uninstall, and an
                // unconditional delete lost that claim and let the route close (IP-1342 fourth review). No row deleted means it was claimed: record that and wait.
                if (!await _collections.WithdrawIfUnclaimedAsync(collection, ct))
                {
                    route.RecordUninstallClaimed(collection.ClaimedUtc ?? now);
                    return false;
                }

                route.ForgetUninstallCollection();
                await _events.FalconRepairRouteAsync(route.HostId, null, "The CrowdStrike uninstall request was withdrawn before the PC took it.", now, ct);
                return true;
            case LogCollectionStatus.Collecting:
                return false;
            case LogCollectionStatus.Completed:
                var result = HardwareFacts.Read(collection.HardwareJson)?.Actions?.FirstOrDefault(a => a.Action == UninstallAction);
                route.ForgetUninstallCollection();
                if (FalconUninstallAnswers.RemovedFalcon(result) && route.UninstalledUtc is null)
                {
                    await RecordLateUninstallAsync(route, now, "The PC had already removed CrowdStrike when the route failed: it is being put back.", ct);
                }
                else if (route.UninstalledUtc is null)
                {
                    await RecordIfFalconWentMissingAsync(route, collection.RequestedUtc, now, ct);
                }

                return true;
            default:
                // The request failed or expired with no answer. If the PC took it and removed Falcon, the upload may be what was lost.
                route.ForgetUninstallCollection();
                await RecordIfFalconWentMissingAsync(route, collection.RequestedUtc, now, ct);
                return true;
        }
    }

    /// <summary>The PC's own security-agent report says Falcon is missing, reported after the request was made: it was removed, whatever the
    /// lost answer said. Recorded as an uninstall, so it is reinstalled and the people are told.</summary>
    private async Task RecordIfFalconWentMissingAsync(FalconRepairRoute route, DateTimeOffset since, DateTimeOffset now, CancellationToken ct)
    {
        var gone = (await _agents.GetForHostAsync(route.HostId, ct))
            .Any(r => string.Equals(r.Provider, FalconTagging.FalconTag.Provider, StringComparison.OrdinalIgnoreCase)
                && r.Status == SecurityAgentStatus.Missing && r.LastReportedUtc > since);
        if (gone && route.UninstalledUtc is null)
        {
            await RecordLateUninstallAsync(route, now, "The PC reports no CrowdStrike, so it was removed although the answer never arrived: it is being put back.", ct);
        }
    }

    private async Task RecordLateUninstallAsync(FalconRepairRoute route, DateTimeOffset now, string detail, CancellationToken ct)
    {
        route.RecordUninstalledAfterFailure(now);
        await _events.FalconRepairRouteAsync(route.HostId, null, detail, now, ct);
        await AlertAsync(route, "CrowdStrike was removed from the PC and the route has stopped. Kintsugi is putting it back.", ct);
    }

    /// <summary>
    /// A PC took the uninstall request and the route has no answer: Falcon may be gone. The route is not closed on a guess. A report made after the claim
    /// settles it: Missing is an uninstall (recorded, the reinstall queued, the people told); Ok, once the uninstaller's own time has passed, means it was
    /// never removed or is back, and the route closes. Until one of those, it stays open and alerts after 24 hours, then daily (IP-1342 third review).
    /// </summary>
    private async Task WatchUnknownUninstallAsync(FalconRepairRoute route, DateTimeOffset claimed, DateTimeOffset now, CancellationToken ct)
    {
        var row = (await _agents.GetForHostAsync(route.HostId, ct))
            .FirstOrDefault(r => string.Equals(r.Provider, FalconTagging.FalconTag.Provider, StringComparison.OrdinalIgnoreCase));
        if (row is { Status: SecurityAgentStatus.Missing } && row.CheckedAtUtc > claimed)
        {
            await RecordLateUninstallAsync(route, now, "The PC reports no CrowdStrike, so it was removed although the answer never arrived: it is being put back.", ct);
            await QueueReinstallAsync(route, now, ct);
            return;
        }

        // The PC's own check time and the time the server received the report must both be past the claim and the grace: a PC whose clock runs fast can
        // date an Ok check made before the claim as after it, but not make the server receive it later (IP-1342 fourth review).
        if (row is { Status: SecurityAgentStatus.Ok }
            && row.CheckedAtUtc > claimed + FalconRepairRoute.UninstallSettleGrace && row.LastReportedUtc > claimed + FalconRepairRoute.UninstallSettleGrace)
        {
            route.MarkReinstallDone();
            await _events.FalconRepairRouteAsync(route.HostId, null, "The PC reports CrowdStrike ok after the uninstall request, so it was not removed (or is back).", now, ct);
            return;
        }

        if (now - claimed > FalconRepairRoute.UnknownUninstallAlertAfter && (route.ReinstallAlertedUtc is not { } last || now - last >= FalconRepairRoute.ReinstallAlertEvery))
        {
            route.NoteReinstallAlert(now);
            await AlertAsync(route, "The PC took the CrowdStrike uninstall request and has not said whether CrowdStrike was removed. It has sent no security report since. Check it.", ct);
        }
    }

    /// <summary>Done when the reinstall job is Verified, or Falcon reports ok again after the uninstall (somebody put it back by hand). Otherwise the
    /// route stays open and the people are told, at most once a day, that this PC has no CrowdStrike.</summary>
    private async Task WatchReinstallAsync(FalconRepairRoute route, DateTimeOffset now, CancellationToken ct)
    {
        if (route.UninstalledUtc is not { } uninstalled)
        {
            if (route.UninstallClaimedUtc is { } claimed)
            {
                await WatchUnknownUninstallAsync(route, claimed, now, ct);
            }
            else
            {
                route.MarkReinstallDone(); // no PC ever took the request: nothing was removed
            }

            return;
        }

        var job = route.ReinstallJobId is { } jobId ? await _installs.GetJobAsync(jobId, ct) : null;
        var reported = (await _agents.GetForHostAsync(route.HostId, ct))
            .Any(r => string.Equals(r.Provider, FalconTagging.FalconTag.Provider, StringComparison.OrdinalIgnoreCase)
                && r.Status == SecurityAgentStatus.Ok && r.LastReportedUtc > uninstalled);
        if (job?.Status == SecurityInstallStatus.Verified || reported)
        {
            route.MarkReinstallDone();
            await _events.FalconRepairRouteAsync(route.HostId, null, "CrowdStrike is back on this PC.", now, ct);
            await AlertAsync(route, "CrowdStrike is back on the PC.", ct);
            return;
        }

        string? problem = null;
        if (job is not null && job.Status is SecurityInstallStatus.Failed or SecurityInstallStatus.PrechecksFailed)
        {
            problem = $"CrowdStrike's reinstall failed ({job.Reason ?? "no reason given"}) and a person has to put it back.";
        }
        else if (now - (route.ReinstallQueuedUtc ?? route.StateChangedAtUtc) > FalconRepairRoute.ReinstallWithin)
        {
            problem = "CrowdStrike has still not been verified back within 3 days.";
        }

        if (problem is not null && (route.ReinstallAlertedUtc is not { } last || now - last >= FalconRepairRoute.ReinstallAlertEvery))
        {
            route.NoteReinstallAlert(now);
            await AlertAsync(route, $"This PC has no CrowdStrike. {problem}", ct);
        }
    }

    private async Task QueueReinstallAsync(FalconRepairRoute route, DateTimeOffset now, CancellationToken ct)
    {
        var host = await _hosts.GetByIdAsync(route.HostId, ct) ?? throw new ExternalServiceException("The host is gone, so there is nothing to put CrowdStrike back on.");
        var job = SecurityAgentInstallJob.ForRepairRoute(
            host.Id, FalconTagging.FalconTag.Provider, PlatformBucket.From(host.OperatingSystem), route.SensorVersionBefore!, route.Id, now);
        await _installs.AddJobAsync(job, ct);
        route.RecordReinstallJob(job.Id);
        route.RecordReinstallQueued(now);
        // Saved now: the job is read back by id straight after, and a query does not see an unsaved add.
        await _unitOfWork.SaveChangesAsync(ct);
        await _events.FalconRepairRouteAsync(route.HostId, null, $"CrowdStrike's reinstall is queued at the version this PC had ({route.SensorVersionBefore}).", now, ct);
    }

    /// <summary>Deletes the policy, then the group, only the ids this route stored. True when both are gone.</summary>
    private async Task<bool> CleanUpAsync(FalconRepairRoute route, CancellationToken ct)
    {
        try
        {
            if (route.PolicyId is { } policy)
            {
                await _falcon.DeletePolicyAsync(policy, FalconRepairRoute.PolicyName(route.Id), ct);
            }

            if (route.GroupId is { } group)
            {
                await _falcon.DeleteHostGroupAsync(group, FalconRepairRoute.GroupName(route.Id), ct);
            }

            return true;
        }
        catch (ExternalServiceException ex)
        {
            route.NoteProblem($"The temporary Falcon objects are not deleted yet: {ex.Message}");
            return false;
        }
    }

    private async Task MoveAsync(FalconRepairRoute route, FalconRepairRouteState next, string detail, DateTimeOffset now, CancellationToken ct)
    {
        route.MoveTo(next, now);
        await _events.FalconRepairRouteAsync(route.HostId, null, detail, now, ct);
    }

    private async Task FailAsync(FalconRepairRoute route, string error, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        route.Fail(error, now);
        await _events.FalconRepairRouteAsync(route.HostId, null, $"Failed: {error}", now, ct);
        if (route.UninstalledUtc is not null)
        {
            await AlertAsync(route, $"The CrowdStrike repair route failed after CrowdStrike was removed: {error} Kintsugi is putting it back.", ct);
        }
    }

    /// <summary>To the CVE alert webhook, else the investigation one. A refused post is not an error: the timeline has the event.</summary>
    private async Task AlertAsync(FalconRepairRoute route, string text, CancellationToken ct)
    {
        var settings = await _settings.GetSettingsAsync(ct);
        if ((settings?.CveAlertWebhookUrl ?? settings?.SlackWebhookUrl) is not { Length: > 0 } webhook)
        {
            return;
        }

        var host = await _hosts.GetByIdAsync(route.HostId, ct);
        try
        {
            await _chat.PostAsync(webhook, $"{host?.Hostname ?? "A PC"}: {text}", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }
}
