using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.DeviceReport;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.FalconTagging;

public static class FalconTag
{
    /// <summary>The only tag Kintsugi ever adds or removes. A Falcon host group is built from it.</summary>
    public const string Name = "FalconGroupingTags/kintsugi-noncompliant";

    public const string Provider = "crowdstrike_falcon";
}

/// <summary>One tag change, for the server log. Never carries a secret: the device id is the AID, not the customer id.</summary>
public record FalconTagChange(Guid HostId, string Hostname, string DeviceId, bool Added, string Reason);

public record FalconTagRunResult(IReadOnlyList<FalconTagChange> Changes, string? Problem, bool Ran);

/// <summary>
/// One tagging run. Does nothing, and calls nothing, while the policy is off.
/// </summary>
/// <remarks>
/// <para>Steps: look at every host and update its non-compliant / compliant clock; tag the hosts that have been
/// non-compliant for the threshold, on their <b>current</b> Falcon device id only; take the tag off hosts that have been
/// compliant for the confirm period, whose device id changed, or that no longer exist; then record the run.</para>
/// <para>The safety limit is applied to additions only: removing the tag is the safe direction and is never held back.
/// When more hosts qualify than the limit, none is tagged and the problem is recorded and returned (the service logs
/// it as an error). A failed Falcon call leaves the records as they were, so the next run tries again.</para>
/// </remarks>
public record RunFalconTaggingCommand : IRequest<FalconTagRunResult>;

public class RunFalconTaggingCommandHandler : IRequestHandler<RunFalconTaggingCommand, FalconTagRunResult>
{
    private readonly IFalconTagRepository _repository;
    private readonly IFalconHostTagger _tagger;
    private readonly IHostRepository _hosts;
    private readonly ISecurityAgentRepository _agents;
    private readonly IWindowsPatchBaselineRepository _baselines;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public RunFalconTaggingCommandHandler(
        IFalconTagRepository repository, IFalconHostTagger tagger, IHostRepository hosts, ISecurityAgentRepository agents,
        IWindowsPatchBaselineRepository baselines, IUnitOfWork unitOfWork, TimeProvider time)
    {
        _repository = repository;
        _tagger = tagger;
        _hosts = hosts;
        _agents = agents;
        _baselines = baselines;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task<FalconTagRunResult> Handle(RunFalconTaggingCommand request, CancellationToken cancellationToken)
    {
        var policy = await _repository.GetPolicyAsync(cancellationToken);
        if (policy is null || !policy.Enabled)
        {
            return new FalconTagRunResult([], null, false);
        }

        var now = _time.GetUtcNow();
        var live = (await _hosts.GetAllAsync(cancellationToken)).Where(h => h.Status != HostStatus.Decommissioned).ToDictionary(h => h.Id);
        var baselines = await _baselines.GetAllAsync(cancellationToken);

        // The device id Falcon gave the host on its last good report. Only this id is ever tagged.
        var deviceIds = (await _agents.GetAllAsync(cancellationToken))
            .Where(a => a.Provider == FalconTag.Provider && a.Status == SecurityAgentStatus.Ok && !string.IsNullOrWhiteSpace(a.DeviceId))
            .GroupBy(a => a.HostId)
            .ToDictionary(g => g.Key, g => g.First().DeviceId!);
        // The cap is a share of the devices that can be tagged at all. Only a Windows host has a patch verdict, so the
        // Macs and Linux hosts Falcon also knows would otherwise raise the limit and let more Windows PCs be tagged at once.
        var fleet = deviceIds.Keys.Count(id => live.TryGetValue(id, out var host) && DevicePlatform.Of(host.OperatingSystem) == "Windows");

        var rows = (await _repository.GetAllAsync(cancellationToken)).ToDictionary(r => r.HostId);
        foreach (var host in live.Values)
        {
            var verdict = WindowsPatchCompliance.Of(host.OperatingSystem, host.OperatingSystemVersionId, host.LastSeenUtc, baselines, now);
            if (verdict?.State is not (WindowsPatchCompliance.NonCompliant or WindowsPatchCompliance.Compliant))
            {
                continue;
            }

            var nonCompliant = verdict.Value.State == WindowsPatchCompliance.NonCompliant;
            if (!rows.TryGetValue(host.Id, out var row))
            {
                if (!nonCompliant)
                {
                    continue; // nothing to track for a host that was never behind
                }

                row = HostFalconTag.Create(host.Id);
                rows[host.Id] = row;
                await _repository.AddAsync(row, cancellationToken);
            }

            row.Observe(nonCompliant, now);
        }

        var threshold = TimeSpan.FromDays(policy.ThresholdDays);
        var confirm = TimeSpan.FromHours(policy.ConfirmCompliantHours);
        var toAdd = new List<(HostFalconTag Row, string DeviceId)>();
        var toRemove = new List<(HostFalconTag Row, string DeviceId, string Reason, bool Forget)>();
        foreach (var row in rows.Values)
        {
            if (!live.TryGetValue(row.HostId, out _))
            {
                // The host is gone: take its tag off (if it has one) and forget it.
                if (row.TaggedDeviceId is not null)
                {
                    toRemove.Add((row, row.TaggedDeviceId, "the host no longer exists", true));
                }
                else
                {
                    _repository.Remove(row);
                }

                continue;
            }

            deviceIds.TryGetValue(row.HostId, out var current);
            if (row.TaggedDeviceId is not null && row.CompliantSinceUtc is { } since && now - since >= confirm)
            {
                toRemove.Add((row, row.TaggedDeviceId, $"compliant for {policy.ConfirmCompliantHours} hours", false));
            }
            else if (row.TaggedDeviceId is not null && current is not null && current != row.TaggedDeviceId)
            {
                toRemove.Add((row, row.TaggedDeviceId, "the device id changed", false));
            }

            var due = row.NonCompliantSinceUtc is { } behind && now - behind >= threshold;
            if (due && current is not null && row.TaggedDeviceId != current)
            {
                toAdd.Add((row, current));
            }
        }

        string? problem = null;
        var changes = new List<FalconTagChange>();

        if (toAdd.Count > policy.AddLimit(fleet))
        {
            problem = $"Refused to tag {toAdd.Count} devices: that is more than {policy.MaxPercent}% of the {fleet} Windows devices Falcon knows (limit {policy.AddLimit(fleet)}). Nothing was tagged. Check the patch baselines, then raise the limit or wait.";
            toAdd.Clear();
        }

        problem = await Apply(toRemove.Select(r => (r.Row, r.DeviceId, r.Reason)).ToList(), add: false, live, changes, problem, cancellationToken, now);
        // A row whose old tag could not be removed still holds it: tagging the new id now would forget the old one for good.
        // It waits for the next run, when the removal is tried again.
        problem = await Apply(toAdd.Where(r => r.Row.TaggedDeviceId is null).Select(r => (r.Row, r.DeviceId, $"non-compliant for {policy.ThresholdDays} days or more")).ToList(), add: true, live, changes, problem, cancellationToken, now);

        // A forgotten row is dropped only once its tag is off.
        foreach (var (row, _, _, forget) in toRemove)
        {
            if (forget && row.TaggedDeviceId is null)
            {
                _repository.Remove(row);
            }
        }

        policy.RecordRun(changes.Count(c => c.Added), changes.Count(c => !c.Added), problem, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new FalconTagRunResult(changes, problem, true);
    }

    /// <summary>One batch to Falcon. Marks the rows only after Falcon said yes; on failure they stay as they were.</summary>
    private async Task<string?> Apply(
        List<(HostFalconTag Row, string DeviceId, string Reason)> items, bool add, Dictionary<Guid, Host> live,
        List<FalconTagChange> changes, string? problem, CancellationToken cancellationToken, DateTimeOffset now)
    {
        if (items.Count == 0)
        {
            return problem;
        }

        IReadOnlySet<string> notChanged;
        try
        {
            notChanged = await _tagger.SetTagAsync(items.Select(i => i.DeviceId).Distinct().ToList(), add, cancellationToken);
        }
        catch (ExternalServiceException ex)
        {
            var failed = $"Falcon did not {(add ? "add" : "remove")} the tag for {items.Count} devices (will retry): {ex.Message}";
            return problem is null ? failed : $"{problem} {failed}";
        }

        // Per device: the ones Falcon refused stay as they were and are tried again; the rest are marked.
        var refused = items.Count(i => notChanged.Contains(i.DeviceId));
        if (refused > 0)
        {
            var failed = $"Falcon did not {(add ? "add" : "remove")} the tag for {refused} of {items.Count} devices (will retry).";
            problem = problem is null ? failed : $"{problem} {failed}";
        }

        foreach (var (row, deviceId, reason) in items.Where(i => !notChanged.Contains(i.DeviceId)))
        {
            if (add)
            {
                row.MarkTagged(deviceId, now);
            }
            else
            {
                row.MarkUntagged();
            }

            changes.Add(new FalconTagChange(row.HostId, live.TryGetValue(row.HostId, out var h) ? h.Hostname : "(deleted host)", deviceId, add, reason));
        }

        return problem;
    }
}

public record FalconTagPolicyDto(bool Enabled, int ThresholdDays, int MaxPercent, int ConfirmCompliantHours, DateTimeOffset? LastRunUtc, int? LastRunTagged, int? LastRunUntagged, string? LastProblem, DateTimeOffset? LastProblemUtc);

public record GetFalconTagPolicyQuery : IRequest<FalconTagPolicyDto>;

/// <summary>Saves the tagging policy. <see cref="Enabled"/> false switches the feature off completely: no Falcon call is made.
/// Tags already set are left where they are; turn it off only after IT has removed them, or accept that they stay.</summary>
public record UpdateFalconTagPolicyCommand(bool Enabled, int? ThresholdDays, int? MaxPercent, int? ConfirmCompliantHours) : IRequest<FalconTagPolicyDto>;

public class UpdateFalconTagPolicyCommandValidator : AbstractValidator<UpdateFalconTagPolicyCommand>
{
    public UpdateFalconTagPolicyCommandValidator()
    {
        RuleFor(x => x.ThresholdDays).InclusiveBetween(1, 90).When(x => x.ThresholdDays is not null);
        RuleFor(x => x.MaxPercent).InclusiveBetween(1, 100).When(x => x.MaxPercent is not null);
        RuleFor(x => x.ConfirmCompliantHours).InclusiveBetween(0, 168).When(x => x.ConfirmCompliantHours is not null);
    }
}

public class FalconTagPolicyHandlers :
    IRequestHandler<GetFalconTagPolicyQuery, FalconTagPolicyDto>,
    IRequestHandler<UpdateFalconTagPolicyCommand, FalconTagPolicyDto>
{
    private readonly IFalconTagRepository _repository;
    private readonly IUnitOfWork _unitOfWork;

    public FalconTagPolicyHandlers(IFalconTagRepository repository, IUnitOfWork unitOfWork)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public async Task<FalconTagPolicyDto> Handle(GetFalconTagPolicyQuery request, CancellationToken cancellationToken) =>
        ToDto(await _repository.GetPolicyAsync(cancellationToken));

    public async Task<FalconTagPolicyDto> Handle(UpdateFalconTagPolicyCommand request, CancellationToken cancellationToken)
    {
        var policy = await _repository.GetPolicyAsync(cancellationToken);
        if (policy is null)
        {
            policy = FalconTagPolicy.Create(request.Enabled, request.ThresholdDays, request.MaxPercent, request.ConfirmCompliantHours);
            await _repository.AddPolicyAsync(policy, cancellationToken);
        }
        else
        {
            policy.Update(request.Enabled, request.ThresholdDays, request.MaxPercent, request.ConfirmCompliantHours);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return ToDto(policy);
    }

    private static FalconTagPolicyDto ToDto(FalconTagPolicy? p) =>
        p is null
            ? new FalconTagPolicyDto(false, FalconTagPolicy.DefaultThresholdDays, FalconTagPolicy.DefaultMaxPercent, FalconTagPolicy.DefaultConfirmCompliantHours, null, null, null, null, null)
            : new FalconTagPolicyDto(p.Enabled, p.ThresholdDays, p.MaxPercent, p.ConfirmCompliantHours, p.LastRunUtc, p.LastRunTagged, p.LastRunUntagged, p.LastProblem, p.LastProblemUtc);
}
