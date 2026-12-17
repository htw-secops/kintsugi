using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One reveal of a local administrator password (IP-1272): who, when, why, and which generation of which machine. Append-only
/// and standing on its own, exactly as <see cref="BitLockerKeyReveal"/> is: no foreign key to the host or to the escrow row,
/// and copies of the serial, hostname and ids. Cloud KMS's audit log names only the server's service account, so this is the
/// only record of which person read a password. The host's <c>LocalAdminPasswordRevealed</c> event goes with the host's row
/// and the escrow row is pruned, so neither can be that record. Nothing deletes from this table (Decisions: "kept forever").
/// </summary>
public class LocalAdminPasswordReveal : BaseEntity
{
    public const int MaxReasonLength = 500;
    public const int MaxActorLength = 200;

    /// <summary>The host at the time, or null when it had already been removed. A plain column, not a foreign key.</summary>
    public Guid? HostId { get; private set; }

    public string SerialNumber { get; private set; } = default!;

    public string Hostname { get; private set; } = default!;

    public string AccountName { get; private set; } = default!;

    /// <summary>The escrow row, kept as a plain id: the row may be pruned before this record is.</summary>
    public Guid PasswordId { get; private set; }

    public Guid GenerationId { get; private set; }

    /// <summary>The row's status at the moment of the reveal.</summary>
    public LocalAdminPasswordStatus Status { get; private set; }

    public DateTimeOffset RevealedUtc { get; private set; }

    /// <summary>The signed-in administrator, from the session, never from the request body.</summary>
    public string RevealedBy { get; private set; } = default!;

    public string Reason { get; private set; } = default!;

    private LocalAdminPasswordReveal()
    {
    }

    public static LocalAdminPasswordReveal Record(LocalAdminPassword password, string revealedBy, string reason, DateTimeOffset now) =>
        new()
        {
            HostId = password.HostId,
            SerialNumber = password.SerialNumber,
            Hostname = password.Hostname,
            AccountName = password.AccountName,
            PasswordId = password.Id,
            GenerationId = password.GenerationId,
            Status = password.Status,
            RevealedUtc = now,
            RevealedBy = revealedBy.Length > MaxActorLength ? revealedBy[..MaxActorLength] : revealedBy,
            Reason = reason.Length > MaxReasonLength ? reason[..MaxReasonLength] : reason,
        };
}
