using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.BitLockerKeys.Commands.ReportBitLockerKeys;

public class ReportBitLockerKeysCommandHandler : IRequestHandler<ReportBitLockerKeysCommand, BitLockerKeysAnswer>
{
    private readonly IHostRepository _hosts;
    private readonly IBitLockerKeyRepository _keys;
    private readonly IBitLockerKeyProtector _protector;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;

    public ReportBitLockerKeysCommandHandler(
        IHostRepository hosts, IBitLockerKeyRepository keys, IBitLockerKeyProtector protector, IHostEventRecorder events, IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _keys = keys;
        _protector = protector;
        _events = events;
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
        // A revealed key gone from the volume is usually a finished rotation (IP-1160), and the host's timeline says so. It
        // is worded as what the server saw, not as a replacement: a report that left the key out because one read failed
        // looks the same, and the key is asked for again if it comes back.
        foreach (var gone in stored.Values.Where(k => k.MountPoint == mountPoint && !listedIds.Contains(k.ProtectorId)))
        {
            if (gone.Supersede(now))
            {
                await _events.BitLockerKeyRotatedAsync(host.Id, $"{gone.ProtectorId} is no longer on the PC after its reveal", now, cancellationToken);
            }
        }

        // Revealed keys this volume still has. Only ones listed in this very report, so the agent is never asked to rotate
        // a protector it does not have.
        var rotate = stored.Values
            .Where(k => k.MountPoint == mountPoint && k.RotationPending && listedIds.Contains(k.ProtectorId))
            .Select(k => k.ProtectorId)
            .Order(StringComparer.Ordinal)
            .ToList();

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new BitLockerKeysAnswer(needed, rotate);
    }
}
