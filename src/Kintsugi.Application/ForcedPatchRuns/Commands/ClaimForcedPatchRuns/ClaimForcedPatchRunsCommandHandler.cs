using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;

namespace Kintsugi.Application.ForcedPatchRuns.Commands.ClaimForcedPatchRuns;

public class ClaimForcedPatchRunsCommandHandler : IRequestHandler<ClaimForcedPatchRunsCommand, IReadOnlyList<ForcedPatchRunDto>>
{
    private readonly IHostRepository _hostRepository;
    private readonly IForcedPatchRunRepository _forcedPatchRunRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IHostEventRecorder _events;
    private readonly IAutomaticPatchGuard? _guard;

    public ClaimForcedPatchRunsCommandHandler(
        IHostRepository hostRepository,
        IForcedPatchRunRepository forcedPatchRunRepository,
        IUnitOfWork unitOfWork,
        IHostEventRecorder events, IAutomaticPatchGuard? guard = null)
    {
        _hostRepository = hostRepository;
        _forcedPatchRunRepository = forcedPatchRunRepository;
        _unitOfWork = unitOfWork;
        _events = events;
        _guard = guard;
    }

    public async Task<IReadOnlyList<ForcedPatchRunDto>> Handle(ClaimForcedPatchRunsCommand request, CancellationToken cancellationToken)
    {
        var host = await _hostRepository.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);

        // An empty list rather than a 404. This route is polled once a minute for the life of the
        // agent process, and a host that is enrolled-but-not-yet-registered (or has just been
        // removed) answering 404 sixty times an hour would fill the log with a failure that is not
        // one: there is simply nothing to patch urgently.
        if (host is null)
        {
            return Array.Empty<ForcedPatchRunDto>();
        }

        var asOfUtc = DateTimeOffset.UtcNow;

        // Not collected, so a request made before maintenance mode began is kept and runs if the host is back
        // in time; it expires on its own after 24 hours otherwise.
        if (host.IsInMaintenance(asOfUtc))
        {
            return Array.Empty<ForcedPatchRunDto>();
        }

        var collectable = await _forcedPatchRunRepository.GetCollectableForHostAsync(host.Id, asOfUtc, cancellationToken);

        if (collectable.Count == 0)
        {
            return Array.Empty<ForcedPatchRunDto>();
        }

        var approved = new List<ForcedPatchRunDto>();
        foreach (var run in collectable)
        {
            if (run.AutomaticCve != null && (_guard == null || run.AutomaticRequester == null ||
                await _guard.ApproveAsync(host, run.ApplicationName, run.Platform, run.AutomaticRequester,
                    null, run.AutomaticCve, cancellationToken) != run.AutomaticCve)) continue;
            if (!run.IsCollectableAt(DateTimeOffset.UtcNow)) continue;
            approved.Add(new(run.Id, run.ApplicationName, run.Platform, run.RequestedUtc));
            run.MarkCollected(asOfUtc);
            await _events.PatchNowPickedUpAsync(host.Id, run.ApplicationName, asOfUtc, cancellationToken);
        }

        if (approved.Count > 0) await _unitOfWork.SaveChangesAsync(cancellationToken);
        return approved;
    }
}
