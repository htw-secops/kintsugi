using Kintsugi.Domain.Common;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One BitLocker recovery password a Windows host escrowed (IP-1158): a numerical-password protector of one volume, kept
/// encrypted so an administrator can reveal it when that PC stops at the recovery screen. See "BitLocker recovery keys"
/// in src/CLAUDE.md; the agent's half is <c>clients/windows-agent/src/bitlocker_keys.rs</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>The password is stored only as <see cref="ProtectedPassword"/></b>, which the Application layer's
/// <c>IBitLockerKeyProtector</c> wrote with the server's Data Protection key ring. This entity never sees the plaintext,
/// so nothing that loads or serialises it can leak one.
/// </para>
/// <para>
/// <b>A row outlives its host</b> (the owner's decision, IP-1157): a laptop that comes back after it was removed may need unlocking
/// to recover its data. So <see cref="HostId"/> is set to null when the host row is deleted, never cascaded, and
/// <see cref="SerialNumber"/> and <see cref="Hostname"/> are copied here so the key can still be found.
/// <see cref="HostRemovedUtc"/> starts the retention clock. A row is matched to a host by serial number, the agent's
/// certificate identity, which is what lets a machine that is removed and enrolled again pick its keys back up.
/// </para>
/// </remarks>
public class BitLockerRecoveryKey : BaseEntity
{
    /// <summary>Longest <see cref="Hostname"/> kept, the same as <c>hosts.Hostname</c>.</summary>
    public const int MaxHostnameLength = 255;

    /// <summary>Longest <see cref="SerialNumber"/> kept, the same as the agent routes' validators allow.</summary>
    public const int MaxSerialNumberLength = 128;

    /// <summary>A protector ID is a GUID in braces: 38 characters.</summary>
    public const int ProtectorIdLength = 38;

    /// <summary>Who revealed it, cut to this. A session's description is an email or a name.</summary>
    public const int MaxActorLength = 320;

    /// <summary>The host it belongs to, or null once that host's row has been deleted.</summary>
    public Guid? HostId { get; private set; }

    /// <summary>The host's serial number, the agent certificate's CN, which is how a report finds its rows.</summary>
    public string SerialNumber { get; private set; } = default!;

    /// <summary>The host's name when it last reported this key, so a removed host's key can be looked up by name.</summary>
    public string Hostname { get; private set; } = default!;

    /// <summary>The volume, as the agent reads it: <c>C:</c>.</summary>
    public string MountPoint { get; private set; } = default!;

    /// <summary>BitLocker's key protector ID, upper-cased, in braces. The recovery screen shows its first 8 characters.</summary>
    public string ProtectorId { get; private set; } = default!;

    /// <summary>The recovery password, protected by <c>IBitLockerKeyProtector</c>. Never the plaintext.</summary>
    public string ProtectedPassword { get; private set; } = default!;

    public DateTimeOffset FirstEscrowedUtc { get; private set; }

    /// <summary>When the host last listed this protector. Refreshed on every check-in that still has it.</summary>
    public DateTimeOffset LastSeenUtc { get; private set; }

    /// <summary>When the host first reported the volume without this protector: removed or rotated on the PC. Null while
    /// current. A superseded key is kept, since a disk restored from an older image still opens with it.</summary>
    public DateTimeOffset? SupersededUtc { get; private set; }

    /// <summary>When the host's removal was requested, or null while it is enrolled.</summary>
    public DateTimeOffset? HostRemovedUtc { get; private set; }

    /// <summary>The last reveal, read by IP-1160's rotation: a revealed password is one somebody has seen.</summary>
    public DateTimeOffset? LastRevealedUtc { get; private set; }

    public string? LastRevealedBy { get; private set; }

    public bool IsCurrent => SupersededUtc is null;

    private BitLockerRecoveryKey()
    {
    }

    public static BitLockerRecoveryKey Escrow(
        Guid hostId, string serialNumber, string hostname, string mountPoint, string protectorId, string protectedPassword, DateTimeOffset now) =>
        new()
        {
            HostId = hostId,
            SerialNumber = serialNumber,
            Hostname = hostname,
            MountPoint = mountPoint.ToUpperInvariant(),
            ProtectorId = protectorId.ToUpperInvariant(),
            ProtectedPassword = Require(protectedPassword),
            FirstEscrowedUtc = now,
            LastSeenUtc = now,
        };

    /// <summary>The host listed this protector again: it is current, it belongs to this host row (a machine enrolled
    /// again gets a new one), and it is no longer a removed host's.</summary>
    public void Seen(Guid hostId, string hostname, DateTimeOffset now)
    {
        HostId = hostId;
        Hostname = hostname;
        LastSeenUtc = now;
        SupersededUtc = null;
        HostRemovedUtc = null;
        MarkUpdated();
    }

    /// <summary>The stored copy could not be decrypted (the key ring was lost), and the agent sent the password again.</summary>
    public void ReplacePassword(string protectedPassword)
    {
        ProtectedPassword = Require(protectedPassword);
        MarkUpdated();
    }

    /// <summary>The host reported the volume without this protector. The first time only: the date is when it went.</summary>
    public void Supersede(DateTimeOffset now)
    {
        if (SupersededUtc is null)
        {
            SupersededUtc = now;
            MarkUpdated();
        }
    }

    /// <summary>The host's removal was requested. The row stays; the retention clock starts.</summary>
    public void HostRemoved(DateTimeOffset now)
    {
        HostRemovedUtc ??= now;
        MarkUpdated();
    }

    public void Revealed(string actor, DateTimeOffset now)
    {
        LastRevealedBy = actor.Length > MaxActorLength ? actor[..MaxActorLength] : actor;
        LastRevealedUtc = now;
        MarkUpdated();
    }

    /// <summary>Whether this row is past retention at <paramref name="cutoff"/>: superseded, or its host removed, before it.</summary>
    public bool ExpiredBefore(DateTimeOffset cutoff) =>
        SupersededUtc < cutoff || HostRemovedUtc < cutoff;

    private static string Require(string protectedPassword) =>
        string.IsNullOrEmpty(protectedPassword)
            ? throw new ArgumentException("A recovery key is stored protected, never empty.", nameof(protectedPassword))
            : protectedPassword;
}
