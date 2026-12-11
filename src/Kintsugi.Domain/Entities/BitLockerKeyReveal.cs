using Kintsugi.Domain.Common;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One reveal of a BitLocker recovery password (IP-1158): who, when, why, and which key of which machine. Append-only, and
/// standing on its own: no foreign key to the host or to the key, and copies of the serial number, hostname and protector
/// ID. That is the point of it. The host's <c>BitLockerKeyRevealed</c> event goes with the host's row (host events cascade)
/// and is pruned by the activity retention, and the key row itself is pruned 12 months after it stops being current, so
/// neither can be the record of who has read a recovery password. This table is, and it is what the Auditing settings'
/// shipper is to send (see "Audit event shipping" in src/CLAUDE.md). Nothing deletes from it.
/// </summary>
public class BitLockerKeyReveal : BaseEntity
{
    public const int MaxReasonLength = 500;

    /// <summary>The key row, kept as a plain id: the row may be pruned before this record is.</summary>
    public Guid KeyId { get; private set; }

    /// <summary>The host at the time, or null when it had already been removed.</summary>
    public Guid? HostId { get; private set; }

    public string SerialNumber { get; private set; } = default!;

    public string Hostname { get; private set; } = default!;

    public string ProtectorId { get; private set; } = default!;

    public DateTimeOffset RevealedUtc { get; private set; }

    /// <summary>The signed-in administrator, from the session, never from the request body.</summary>
    public string RevealedBy { get; private set; } = default!;

    /// <summary>Why, as the administrator typed it.</summary>
    public string Reason { get; private set; } = default!;

    private BitLockerKeyReveal()
    {
    }

    public static BitLockerKeyReveal Record(BitLockerRecoveryKey key, string revealedBy, string reason, DateTimeOffset now) =>
        new()
        {
            KeyId = key.Id,
            HostId = key.HostId,
            SerialNumber = key.SerialNumber,
            Hostname = key.Hostname,
            ProtectorId = key.ProtectorId,
            RevealedUtc = now,
            RevealedBy = revealedBy.Length > BitLockerRecoveryKey.MaxActorLength ? revealedBy[..BitLockerRecoveryKey.MaxActorLength] : revealedBy,
            Reason = reason.Length > MaxReasonLength ? reason[..MaxReasonLength] : reason,
        };
}
