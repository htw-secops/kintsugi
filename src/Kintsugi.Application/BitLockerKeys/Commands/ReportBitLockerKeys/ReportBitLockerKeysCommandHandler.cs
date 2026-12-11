using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.BitLockerKeys.Commands.ReportBitLockerKeys;

public class ReportBitLockerKeysCommandHandler : IRequestHandler<ReportBitLockerKeysCommand, BitLockerKeysAnswer>
{
    private readonly IHostRepository _hosts;
    private readonly IBitLockerKeyRepository _keys;
    private readonly IBitLockerKeyProtector _protector;
    private readonly IUnitOfWork _unitOfWork;

    public ReportBitLockerKeysCommandHandler(IHostRepository hosts, IBitLockerKeyRepository keys, IBitLockerKeyProtector protector, IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _keys = keys;
        _protector = protector;
        _unitOfWork = unitOfWork;
    }

    public async Task<BitLockerKeysAnswer> Handle(ReportBitLockerKeysCommand request, CancellationToken cancellationToken)
    {
        // A host whose removal was requested is answered like every other agent route answers it: it is about to
        // uninstall, and its keys are already kept.
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);
        if (host is null || host.DeletedAtUtc is not null)
        {
            throw new NotFoundException($"No host is registered with serial number '{request.SerialNumber}'.");
        }

        var now = DateTimeOffset.UtcNow;
        var mountPoint = request.MountPoint.ToUpperInvariant();
        // By serial, not host id: a machine removed and enrolled again is a new host row with the same certificate CN,
        // and its keys are the same keys.
        var stored = (await _keys.GetForSerialAsync(request.SerialNumber, cancellationToken))
            .ToDictionary(k => k.ProtectorId, StringComparer.Ordinal);
        var listed = request.Protectors
            .Select(p => (Id: BitLockerKeyRules.Normalise(p.Id), p.RecoveryPassword))
            .DistinctBy(p => p.Id)
            .ToList();

        var needed = new List<string>();
        foreach (var (id, password) in listed)
        {
            if (stored.TryGetValue(id, out var key))
            {
                key.Seen(host.Id, host.Hostname, now);
                // A copy this ring cannot open is as good as none: ask again, so a lost key ring heals on every host that
                // still checks in. A copy that opens is never overwritten by what an agent sends.
                if (!_protector.TryUnprotect(key.ProtectedPassword, out _))
                {
                    if (password is null)
                    {
                        needed.Add(id);
                    }
                    else
                    {
                        key.ReplacePassword(_protector.Protect(password));
                    }
                }
            }
            else if (password is null)
            {
                needed.Add(id);
            }
            else
            {
                await _keys.AddAsync(
                    BitLockerRecoveryKey.Escrow(host.Id, host.SerialNumber, host.Hostname, mountPoint, id, _protector.Protect(password), now),
                    cancellationToken);
            }
        }

        // What this volume had before and no longer lists was removed or rotated on the PC. Kept, marked, and pruned
        // 12 months on: a disk restored from an older image still opens with it.
        var listedIds = listed.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in stored.Values.Where(k => k.MountPoint == mountPoint && !listedIds.Contains(k.ProtectorId)))
        {
            gone.Supersede(now);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new BitLockerKeysAnswer(needed);
    }
}
