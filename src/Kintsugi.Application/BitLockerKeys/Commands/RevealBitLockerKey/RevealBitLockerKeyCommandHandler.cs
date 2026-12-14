using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.BitLockerKeys.Commands.RevealBitLockerKey;

public class RevealBitLockerKeyCommandHandler : IRequestHandler<RevealBitLockerKeyCommand, RevealedBitLockerKeyDto>
{
    private readonly IBitLockerKeyRepository _keys;
    private readonly IBitLockerKeyProtector _protector;
    private readonly IHostRepository _hosts;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;

    public RevealBitLockerKeyCommandHandler(
        IBitLockerKeyRepository keys,
        IBitLockerKeyProtector protector,
        IHostRepository hosts,
        IHostEventRecorder events,
        IUnitOfWork unitOfWork)
    {
        _keys = keys;
        _protector = protector;
        _hosts = hosts;
        _events = events;
        _unitOfWork = unitOfWork;
    }

    public async Task<RevealedBitLockerKeyDto> Handle(RevealBitLockerKeyCommand request, CancellationToken cancellationToken)
    {
        var key = await _keys.GetByIdAsync(request.Id, cancellationToken)
            ?? throw new NotFoundException($"No BitLocker recovery key is escrowed with id '{request.Id}'.");

        // Nothing was read, so nothing is recorded, as for the assigned person.
        if (!_protector.TryUnprotect(key.ProtectedPassword, out var password))
        {
            throw new ConflictException(
                "This recovery key cannot be decrypted with the server's current key ring. If the PC still checks in, it sends the key "
                + "again at its next check-in; otherwise restore the key ring from its backup.");
        }

        var now = DateTimeOffset.UtcNow;
        var reason = request.Reason.Trim();
        key.Revealed(request.Actor, now);
        await _keys.AddRevealAsync(BitLockerKeyReveal.Record(key, request.Actor, reason, now), cancellationToken);
        if (key.HostId is { } hostId && await _hosts.GetByIdAsync(hostId, cancellationToken) is not null)
        {
            await _events.BitLockerKeyRevealedAsync(hostId, request.Actor, $"{key.ProtectorId}: {reason}", now, cancellationToken);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return new RevealedBitLockerKeyDto(key.Id, key.ProtectorId, password);
    }
}
