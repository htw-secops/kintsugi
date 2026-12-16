using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Application.PatchFailures.Commands.ReportPatchFailure;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.UpdateHistory;

/// <summary>
/// Turns a failed install in Windows' own update history into the same open failure a failed Patch now gives, and keeps
/// retrying it until Windows says it installed. So it has a plain-words cause, an agent repair, a line on the timeline
/// and a place in Autonomy without a second code path.
/// </summary>
/// <remarks>
/// <para>
/// <b>Failed and "succeeded with errors" are both failures here.</b> Windows' result 3 means the install finished with
/// errors; it is not a clean success, and a half state nobody retries would be worse than either answer. It is read as
/// failed until a later install succeeds or nothing is left waiting.
/// </para>
/// <para>
/// <b>Only the newest install counts, and only for 14 days.</b> A cumulative update replaces the one before it, so an
/// old failed KB with no later success of its own is usually superseded, not still wrong. Filing every such row on the
/// first report would put a long-fixed PC in Autonomy.
/// </para>
/// <para>
/// <b>Rows it did not file are left alone.</b> A failure the agent filed itself already has its own retry and its real
/// output, and one row is kept per (host, application): filing over it would replace that output with this summary.
/// What it files starts with <see cref="Marker"/>, which is how it finds its own rows to close.
/// </para>
/// <para>
/// <b>The retry has limits, because every try is a visible patching countdown on a person's PC.</b> At most
/// <see cref="MaxRetries"/> Patch nows per failure, the second a day after the first and the third three days after the
/// second (<see cref="Waits"/>); after that the failure stays open in Autonomy for a person and nothing more is sent. It is raised
/// only from a history report, so a PC that is offline sends none and one that returns collects at most the one live
/// instruction (it expires after a day). Never for a server (IP-1128: only an administrator's run patches one), never for a host in maintenance, never while one is live, and never for a
/// cause a retry cannot fix: a full disk is retried by <c>ReportUpdateDownloadsCommandHandler</c> once space is freed, and
/// one the agent repairs itself (<see cref="OperatingSystemUpdateFailure.Cause.KintsugiRepairs"/>) is left to the agent. It also stops when
/// the failure closes: a later successful install in the history, or no update waiting. The tries are counted from the
/// timeline (Patch now events by <see cref="Requester"/> since the failure first failed), so the count survives the agent's
/// own report replacing the failure's details.
/// </para>
/// </remarks>
public class UpdateHistoryFailureSync
{
    public const string Marker = "Windows Update history:";

    /// <summary>How long a failed install stays worth filing.</summary>
    public static readonly TimeSpan Recent = TimeSpan.FromDays(14);

    /// <summary>Who the timeline says asked for the retry: nobody pressed anything.</summary>
    public const string Requester = "Kintsugi (automatic: Windows reported a failed update)";

    private readonly ISender _sender;
    private readonly IPatchFailureRepository _failures;
    private readonly IForcedPatchRunRepository _forcedRuns;
    private readonly IHostEventRecorder _events;
    private readonly IHostEventRepository _eventHistory;

    public UpdateHistoryFailureSync(
        ISender sender, IPatchFailureRepository failures, IForcedPatchRunRepository forcedRuns, IHostEventRecorder events, IHostEventRepository eventHistory)
    {
        _sender = sender;
        _failures = failures;
        _forcedRuns = forcedRuns;
        _events = events;
        _eventHistory = eventHistory;
    }

    /// <summary>Automatic Patch nows per failure before it is left for a person.</summary>
    public const int MaxRetries = 3;

    /// <summary>The wait before try number n+1 (index n), counted from the previous try. The first has none.</summary>
    public static readonly TimeSpan[] Waits = [TimeSpan.Zero, TimeSpan.FromDays(1), TimeSpan.FromDays(3)];

    /// <summary>How many tries Kintsugi has made for this failure, when the last was, and whether it has stopped.</summary>
    public sealed record RetryPlan(int Used, DateTimeOffset? Last, DateTimeOffset? Next, bool Stopped);

    public static RetryPlan Plan(IEnumerable<HostEvent> events, PatchFailure failure, DateTimeOffset now)
    {
        var tries = events
            .Where(e => e.Kind == HostEventKind.PatchNowRequested && e.Actor == Requester && e.OccurredUtc >= failure.FirstFailedUtc)
            .ToList();
        var used = tries.Sum(e => e.Count);
        DateTimeOffset? last = tries.Count == 0 ? null : tries.Max(e => e.OccurredUtc);
        if (used >= MaxRetries)
        {
            return new RetryPlan(used, last, null, true);
        }

        return new RetryPlan(used, last, last is null ? now : last + Waits[used], false);
    }

    /// <summary>Whether a retry could change anything: not for a full disk (freeing space retries it) or a cause the agent repairs.</summary>
    public static bool RetryCanHelp(string details) =>
        !OperatingSystemUpdateFailure.IsDiskSpace(OperatingSystemUpdateFailure.Windows, details)
        && OperatingSystemUpdateFailure.Explain(OperatingSystemUpdateFailure.Windows, details) is not { KintsugiRepairs: true };

    public static bool IsFailure(UpdateHistoryResult result) => result is UpdateHistoryResult.Failed or UpdateHistoryResult.SucceededWithErrors;

    /// <summary>Whether the host's newest install is a failure that has not been overtaken (the rule the page and the sync share).</summary>
    public static HostUpdateHistoryEntry? NewestInstall(IEnumerable<HostUpdateHistoryEntry> entries) =>
        entries
            .Where(e => e.Operation == UpdateHistoryOperation.Install && (e.Result == UpdateHistoryResult.Succeeded || IsFailure(e.Result)))
            .OrderByDescending(e => e.OccurredUtc)
            .FirstOrDefault();

    public static string Describe(HostUpdateHistoryEntry entry)
    {
        var how = entry.Result == UpdateHistoryResult.Failed ? "failed to install" : "installed with errors";
        var code = string.IsNullOrEmpty(entry.ErrorCode) ? string.Empty : $" Error {entry.ErrorCode}.";
        return $"{Marker} {entry.Title} {how}.{code}";
    }

    public async Task SyncAsync(Host host, IReadOnlyList<HostUpdateHistoryEntry> history, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const string windows = OperatingSystemUpdateFailure.Windows;
        var newest = NewestInstall(history);
        var outstanding = (await _failures.GetOutstandingForApplicationAsync(host.Id, windows, cancellationToken)).FirstOrDefault();
        var events = outstanding is null ? [] : await _eventHistory.GetForHostAsync(host.Id, 500, cancellationToken);
        // Ours when it was filed from the history, or Kintsugi has already retried it (the agent's own report
        // replaces the details, and with them the marker).
        var ours = outstanding is not null
            && (outstanding.Details.StartsWith(Marker, StringComparison.Ordinal) || Plan(events, outstanding, now).Used > 0)
            ? outstanding
            : null;

        // Closed by a later successful install, or by nothing being left to install.
        if (ours is not null
            && ((newest is { Result: UpdateHistoryResult.Succeeded } done && done.OccurredUtc > ours.LastFailedUtc) || host.OperatingSystemUpdateAvailable == false))
        {
            ours.Resolve(PatchFailureResolution.PatchSucceeded);
            return;
        }

        if (newest is null || !IsFailure(newest.Result) || now - newest.OccurredUtc > Recent || host.OperatingSystemUpdateAvailable == false)
        {
            return;
        }

        if (outstanding is not null && ours is null)
        {
            return;
        }

        // Filed once, and again only when the failure changed (another update or code). The same one again says nothing new, and
        // a row whose details the agent has since replaced is never written over: its real output is worth more than this summary.
        var summary = Describe(newest);
        var fresh = outstanding is null
            || (outstanding.Details.StartsWith(Marker, StringComparison.Ordinal) && outstanding.Details != summary && outstanding.LastFailedUtc < newest.OccurredUtc);
        if (fresh)
        {
            await _sender.Send(
                new ReportPatchFailureCommand(host.SerialNumber, windows, null, null, newest.OccurredUtc, summary), cancellationToken);
        }

        var plan = ours is null ? null : Plan(events, ours, now);
        if (!RetryCanHelp(Describe(newest)) || plan is { Stopped: true } || plan?.Next > now)
        {
            return;
        }

        await RetryAsync(host, now, cancellationToken);
    }

    private async Task RetryAsync(Host host, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const string windows = OperatingSystemUpdateFailure.Windows;
        // IP-1128: a server patches nothing by itself, and a retry would start a patch (and maybe a restart) with no
        // administrator asking. The failure is still filed above, so a person sees it in Autonomy.
        if (host.Role == HostRole.Server || host.IsInMaintenance(now))
        {
            return;
        }

        var runs = await _forcedRuns.GetUnexpiredForHostAsync(host.Id, now, cancellationToken);
        if (runs.Any(r => r.ApplicationName.Equals(windows, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        // The row Patch now raises for Windows (see ReportUpdateDownloadsCommandHandler for the same call).
        await _forcedRuns.AddAsync(ForcedPatchRun.Request(host.Id, windows, windows, now, ForcedPatchRun.DefaultLifetime), cancellationToken);
        await _events.PatchNowRequestedAsync(host.Id, windows, Requester, now, cancellationToken);
    }
}
