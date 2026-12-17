using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Hosts.Commands.RequestHostRemoval;

public class RequestHostRemovalCommandHandler : IRequestHandler<RequestHostRemovalCommand, Unit>
{
    private readonly IHostRepository _hostRepository;
    private readonly IBitLockerKeyRepository _bitLockerKeys;
    private readonly ILapsRepository _laps;
    private readonly IUnitOfWork _unitOfWork;

    public RequestHostRemovalCommandHandler(IHostRepository hostRepository, IBitLockerKeyRepository bitLockerKeys, ILapsRepository laps, IUnitOfWork unitOfWork)
    {
        _hostRepository = hostRepository;
        _bitLockerKeys = bitLockerKeys;
        _laps = laps;
        _unitOfWork = unitOfWork;
    }

    public async Task<Unit> Handle(RequestHostRemovalCommand request, CancellationToken cancellationToken)
    {
        var host = await _hostRepository.GetByIdAsync(request.Id, cancellationToken)
            ?? throw new NotFoundException($"No host is registered with id '{request.Id}'.");

        host.RequestRemoval();
        // The host's BitLocker keys stay (IP-1158: a laptop that comes back may need unlocking); this starts their
        // 12 months. The hard delete later only clears their HostId, which is why the clock starts here.
        foreach (var key in await _bitLockerKeys.GetTrackedForHostAsync(host.Id, cancellationToken) ?? [])
        {
            key.HostRemoved(DateTimeOffset.UtcNow);
        }

        // The host's escrowed local administrator passwords stay too (IP-1272), on the same 12 months: a returning laptop is
        // relinked by serial, and an administrator may still need to reveal one.
        foreach (var password in await _laps.GetTrackedPasswordsForHostAsync(host.Id, cancellationToken) ?? [])
        {
            password.HostRemoved(DateTimeOffset.UtcNow);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return Unit.Value;
    }
}
