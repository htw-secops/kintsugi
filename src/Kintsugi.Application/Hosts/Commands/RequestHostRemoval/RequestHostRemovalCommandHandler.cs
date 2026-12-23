using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Hosts.Commands.RequestHostRemoval;

public class RequestHostRemovalCommandHandler : IRequestHandler<RequestHostRemovalCommand, Unit>
{
    private readonly IHostRepository _hostRepository;
    private readonly IBitLockerKeyRepository _bitLockerKeys;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IFalconRepairRouteRepository? _falconRoutes;

    public RequestHostRemovalCommandHandler(IHostRepository hostRepository, IBitLockerKeyRepository bitLockerKeys, IUnitOfWork unitOfWork, IFalconRepairRouteRepository? falconRoutes = null)
    {
        _falconRoutes = falconRoutes;
        _hostRepository = hostRepository;
        _bitLockerKeys = bitLockerKeys;
        _unitOfWork = unitOfWork;
    }

    public async Task<Unit> Handle(RequestHostRemovalCommand request, CancellationToken cancellationToken)
    {
        var host = await _hostRepository.GetByIdAsync(request.Id, cancellationToken)
            ?? throw new NotFoundException($"No host is registered with id '{request.Id}'.");

        // The agent uninstalls itself on a removal request, in the middle of a repair route that holds the host's Falcon objects and may owe it a reinstall.
        if (_falconRoutes is not null && await _falconRoutes.HasOpenForHostAsync(host.Id, cancellationToken))
        {
            throw new ConflictException("A CrowdStrike repair route is still open for this host, so it is not removed. Cancel the route and let it finish first.");
        }

        host.RequestRemoval();
        // The host's BitLocker keys stay (IP-1158: a laptop that comes back may need unlocking); this starts their
        // 12 months. The hard delete later only clears their HostId, which is why the clock starts here.
        foreach (var key in await _bitLockerKeys.GetTrackedForHostAsync(host.Id, cancellationToken) ?? [])
        {
            key.HostRemoved(DateTimeOffset.UtcNow);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return Unit.Value;
    }
}
