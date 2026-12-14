using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.BitLockerKeys;

/// <summary>
/// An escrowed key as a list shows it (IP-1158): the host page's keys and the lookup. **It has no password field, and
/// must never gain one**: the only route that returns a password is the reveal. <c>BitLockerKeyDtoTests</c> serialises it to
/// prove it. Mirrored by hand in the admin UI's <c>bitlocker_key_mapper.dart</c>.
/// </summary>
/// <param name="HostId">The host it belongs to; null once the host's row was deleted.</param>
/// <param name="HostRemoved">The host was removed (its row deleted, or its removal requested).</param>
/// <param name="RotationPending">A reveal asked the PC to replace this key and it still has it (IP-1160). The admin UI shows
/// "Rotation pending" until the PC reports the volume without it.</param>
public record BitLockerKeyDto(
    Guid Id,
    Guid? HostId,
    string Hostname,
    string SerialNumber,
    string MountPoint,
    string ProtectorId,
    DateTimeOffset FirstEscrowedUtc,
    DateTimeOffset LastSeenUtc,
    bool Current,
    DateTimeOffset? SupersededUtc,
    bool HostRemoved,
    DateTimeOffset? LastRevealedUtc,
    string? LastRevealedBy,
    bool RotationPending)
{
    public static BitLockerKeyDto From(BitLockerRecoveryKey key) => new(
        key.Id,
        key.HostId,
        key.Hostname,
        key.SerialNumber,
        key.MountPoint,
        key.ProtectorId,
        key.FirstEscrowedUtc,
        key.LastSeenUtc,
        key.IsCurrent,
        key.SupersededUtc,
        key.HostId is null || key.HostRemovedUtc is not null,
        key.LastRevealedUtc,
        key.LastRevealedBy,
        key.RotationPending);

    /// <summary>Current keys first, then the newest escrowed.</summary>
    public static IReadOnlyList<BitLockerKeyDto> Ordered(IEnumerable<BitLockerRecoveryKey> keys) => keys
        .OrderByDescending(k => k.IsCurrent)
        .ThenByDescending(k => k.FirstEscrowedUtc)
        .Select(From)
        .ToList();
}
