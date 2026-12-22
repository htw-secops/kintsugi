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

public class AdvanceFalconRepairRoutesCommandHandler : IRequestHandler<AdvanceFalconRepairRoutesCommand, FalconRepairRouteRunResult>
{
    private const string UninstallAction = LogCollection.FalconUninstallAction;

    private readonly IFalconRepairRouteRepository _routes;
    private readonly IFalconRepairRouteClient _falcon;
    private readonly IHostRepository _hosts;
    private readonly ILogCollectionRepository _collections;
    private readonly ISecurityAgentInstallRepository _installs;
    private readonly IHostEventRecorder _events;
    private readonly IDeviceInvestigationRepository _settings;
    private readonly IChatWebhookClient _chat;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public AdvanceFalconRepairRoutesCommandHandler(
        IFalconRepairRouteRepository routes, IFalconRepairRouteClient falcon, IHostRepository hosts, ILogCollectionRepository collections,
        ISecurityAgentInstallRepository installs, IHostEventRecorder events, IDeviceInvestigationRepository settings,
        IChatWebhookClient chat, IUnitOfWork unitOfWork, TimeProvider time)
    {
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
        var notes = new List<string>();
        var advanced = 0;
        foreach (var route in await _routes.GetOpenAsync(cancellationToken))
        {
            var before = route.State;
            var beforeError = route.LastError;
            try
            {
                await StepAsync(route, notes, cancellationToken);
            }
            catch (FalconScopeMissingException ex) when (route.State == State.Requested)
            {
                await FailAsync(route, ex.Message, cancellationToken);
            }
            catch (ExternalServiceException ex)
            {
                route.NoteProblem(ex.Message);
            }

            if (route.State != before || route.LastError != beforeError)
            {
                advanced++;
                notes.Add($"Repair route {route.Id}: {before} -> {route.State}{(route.LastError is null ? string.Empty : " (" + route.LastError + ")")}");
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return new FalconRepairRouteRunResult(advanced, notes);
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
        var deviceId = route.FalconDeviceIdBefore!;
        var group = route.GroupId;
        if (group is null)
        {
            group = await _falcon.CreateStaticHostGroupAsync(FalconRepairRoute.GroupName(route.Id), ct);
            route.RecordObjects(group, null);
            await _unitOfWork.SaveChangesAsync(ct);
        }

        await _falcon.AddHostToGroupAsync(group, deviceId, ct);
        var policy = route.PolicyId;
        if (policy is null)
        {
            policy = await _falcon.CreateUninstallProtectionOffPolicyAsync(FalconRepairRoute.PolicyName(route.Id), route.SensorVersionBefore!, ct);
            route.RecordObjects(null, policy);
            await _unitOfWork.SaveChangesAsync(ct);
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

            var collection = LogCollection.Request(route.HostId, route.RequestedBy, 7, LogCollectionDetail.WarningsAndErrors, now, actions: [UninstallAction]);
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
        else if (result.Outcome != "done")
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
        // The server is not told when a repair install ends. A restart after the uninstall settles it, success or rollback, and a
        // restart in the first hour is not counted: the install waits for mains power and a restart before it starts must not bring Falcon back under it.
        if (host?.LastBootUtc is { } boot && boot > since && now - since >= FalconRepairRoute.RepairMinimum)
        {
            await MoveAsync(route, State.Reinstalling, "The repair install has finished (this PC restarted): CrowdStrike is being put back.", now, ct);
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
        if (job is null || job.Status == SecurityInstallStatus.Verified)
        {
            if (job is not null)
            {
                await MoveAsync(route, State.Verified, "CrowdStrike is back and Falcon knows this PC again.", now, ct);
                await AlertAsync(route, "CrowdStrike is back on the PC and verified.", ct);
            }

            return;
        }

        if (job.Status is SecurityInstallStatus.Failed or SecurityInstallStatus.PrechecksFailed)
        {
            await FailAsync(route, $"CrowdStrike's reinstall failed ({job.Reason ?? "no reason given"}).", ct);
        }
        else if (now - route.StateChangedAtUtc > FalconRepairRoute.ReinstallWithin)
        {
            await FailAsync(route, "CrowdStrike was not verified back within 3 days.", ct);
        }
    }

    /// <summary>A failed route still cleans up, and still puts Falcon back if it had been taken off.</summary>
    private async Task FailedStepAsync(FalconRepairRoute route, DateTimeOffset now, CancellationToken ct)
    {
        if (route.UninstalledUtc is not null && route.ReinstallJobId is null)
        {
            await QueueReinstallAsync(route, now, ct);
        }

        if (await CleanUpAsync(route, ct))
        {
            route.MarkCleanupDone();
            await _events.FalconRepairRouteAsync(route.HostId, null, "Cleaned up after the failure: the temporary Falcon policy and group are deleted.", now, ct);
        }
    }

    private async Task QueueReinstallAsync(FalconRepairRoute route, DateTimeOffset now, CancellationToken ct)
    {
        var host = await _hosts.GetByIdAsync(route.HostId, ct) ?? throw new ExternalServiceException("The host is gone, so there is nothing to put CrowdStrike back on.");
        var job = SecurityAgentInstallJob.ForRepairRoute(
            host.Id, FalconTagging.FalconTag.Provider, PlatformBucket.From(host.OperatingSystem), route.SensorVersionBefore!, route.Id, now);
        await _installs.AddJobAsync(job, ct);
        route.RecordReinstallJob(job.Id);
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
