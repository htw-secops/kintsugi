using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.UpdateDownloads.Commands.ReportUpdateDownloads;

public class ReportUpdateDownloadsCommandHandler : IRequestHandler<ReportUpdateDownloadsCommand, int>
{
    /// <summary>Who the timeline says asked for the retry once the disk was freed: nobody pressed anything.</summary>
    public const string DiskFreedRequester = "Kintsugi (automatic: disk space freed)";

    /// <summary>
    /// How much more free space, over the least reported since a disk-space failure, retries it: more than an hour of
    /// Windows' own coming and going, and about what a cumulative update needs beyond what it had.
    /// </summary>
    public const long RetryAfterFreedBytes = 5L * 1024 * 1024 * 1024;

    private const string LowDisk = "low_disk";

    private readonly IHostRepository _hosts;
    private readonly IHostUpdateDownloadRepository _downloads;
    private readonly IPatchFailureRepository _failures;
    private readonly IForcedPatchRunRepository _forcedRuns;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;

    public ReportUpdateDownloadsCommandHandler(
        IHostRepository hosts,
        IHostUpdateDownloadRepository downloads,
        IPatchFailureRepository failures,
        IForcedPatchRunRepository forcedRuns,
        IHostEventRecorder events,
        IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _downloads = downloads;
        _failures = failures;
        _forcedRuns = forcedRuns;
        _events = events;
        _unitOfWork = unitOfWork;
    }

    /// <returns>How many updates the host now has on record.</returns>
    public async Task<int> Handle(ReportUpdateDownloadsCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);
        if (host is null || host.DeletedAtUtc is not null)
        {
            throw new NotFoundException($"No host is registered with serial number '{request.SerialNumber}'.");
        }

        var now = DateTimeOffset.UtcNow;
        var known = (await _downloads.GetForHostAsync(host.Id, cancellationToken))
            .ToDictionary(d => d.UpdateId, StringComparer.OrdinalIgnoreCase);
        // Read before the rows below take the new report.
        var wasLowOnDisk = known.Values.Any(d => IsLowOnDisk(d.State, d.Detail));

        // Include offers written by earlier servers before a rename or removal.
        // Re-reading those offers must not renew their server receipt time.
        foreach (var prior in known.Values)
            host.ObserveFrameworkOffer(prior.Title, prior.LastReportedUtc);
        foreach (var update in request.Updates)
        {
            host.ObserveFrameworkOffer(update.Title, now);
            var state = ReportUpdateDownloadsCommandValidator.WireNames[update.State];
            var detail = string.IsNullOrEmpty(update.Detail) ? null : update.Detail;
            if (known.Remove(update.UpdateId, out var existing))
            {
                existing.Report(update.Title, state, detail, now);
            }
            else
            {
                await _downloads.AddAsync(
                    HostUpdateDownload.Create(host.Id, update.UpdateId.ToLowerInvariant(), update.Title, state, detail, now), cancellationToken);
            }
        }

        // What is left was reported before and is not in this list: installed or superseded, so no longer pending.
        foreach (var gone in known.Values)
        {
            _downloads.Remove(gone);
        }

        var reported = request.Updates.Select(u => (State: ReportUpdateDownloadsCommandValidator.WireNames[u.State], u.Detail)).ToList();
        var lowDiskCleared = wasLowOnDisk && reported.Any(r => HadRoom(r.State, r.Detail)) && !reported.Any(r => IsLowOnDisk(r.State, r.Detail));
        if (lowDiskCleared || request.SystemDriveFreeBytes is not null)
        {
            await RetryWindowsUpdateIfDiskFreedAsync(host, lowDiskCleared, request.SystemDriveFreeBytes, now, cancellationToken);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return request.Updates.Count;
    }

    private static bool IsLowOnDisk(UpdateDownloadState state, string? detail) => state == UpdateDownloadState.Blocked && detail == LowDisk;

    /// <summary>
    /// What the agent writes only once its free-space check has passed, since <c>update_download.rs</c> checks the system
    /// drive before anything else: a download started or failed, or one held back for another reason. Ready says nothing,
    /// because an update already on disk is reported Ready however full the disk is.
    /// </summary>
    private static bool HadRoom(UpdateDownloadState state, string? detail) =>
        state is UpdateDownloadState.Downloading or UpdateDownloadState.Failed || (state == UpdateDownloadState.Blocked && detail != LowDisk);

    /// <summary>
    /// Sends a Windows update that failed for lack of space again as Patch now once space has been freed, rather than
    /// waiting for the next patch cycle or for a person to press it. Freed is either of two signals: the system drive
    /// has just gone from too full to download to having room (every agent that reports downloads), or its free space
    /// is <see cref="RetryAfterFreedBytes"/> above the least reported since the failure (an agent that sends the
    /// figure, which covers a disk already past the agent's 10 GB line when the install failed). Only on a change, never
    /// on every report with room: a disk with room to download and not to install would otherwise be retried every hour.
    /// Whether it worked is the agent's next report, which closes the failure or counts another try, as for any Patch now.
    /// </summary>
    private async Task RetryWindowsUpdateIfDiskFreedAsync(
        Host host, bool lowDiskCleared, long? freeBytes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const string windows = OperatingSystemUpdateFailure.Windows;
        var failure = (await _failures.GetOutstandingForApplicationAsync(host.Id, windows, cancellationToken))
            .FirstOrDefault(f => OperatingSystemUpdateFailure.IsDiskSpace(f.ApplicationName, f.Details));
        if (failure is null)
        {
            return;
        }

        // Noted whatever happens next, so the least since the failure is kept while the host is in maintenance too.
        var risen = freeBytes is { } free && failure.NoteFreeSpace(free, RetryAfterFreedBytes);
        // RequestForcedPatchRunsCommandHandler refuses a host in maintenance too: somebody is working on it.
        if (!(lowDiskCleared || risen) || host.IsInMaintenance(now))
        {
            return;
        }

        // One still waiting to be collected, or one sent since the last failure (a person's Patch now), is already the retry.
        var runs = await _forcedRuns.GetUnexpiredForHostAsync(host.Id, now, cancellationToken);
        if (runs.Any(r => r.ApplicationName.Equals(windows, StringComparison.OrdinalIgnoreCase)
                          && (r.CollectedUtc is null || r.RequestedUtc > failure.LastFailedUtc)))
        {
            return;
        }

        // The row the host page's Patch now raises (windowsPatchNowName and windowsPatchNowPlatform in patch_health_model.dart).
        await _forcedRuns.AddAsync(ForcedPatchRun.Request(host.Id, windows, windows, now, ForcedPatchRun.DefaultLifetime), cancellationToken);
        await _events.PatchNowRequestedAsync(host.Id, windows, DiskFreedRequester, now, cancellationToken);
        // A retry that reports nothing back (the update no longer offered) would otherwise be sent again each day, once
        // this run expires and the rise above the old least still stands.
        failure.ForgetFreeSpace();
    }
}
