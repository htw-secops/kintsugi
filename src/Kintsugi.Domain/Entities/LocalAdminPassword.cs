using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One escrowed local-administrator password (IP-1272), **as ciphertext only**: the agent encrypts it on the device to a
/// Cloud KMS public key (RSA-OAEP, SHA-256), and the server holds the result. Each reveal is a KMS decrypt, recorded in
/// Cloud Audit Logs as well as on the host's timeline. A database backup is therefore not every device's admin password.
/// </summary>
public class LocalAdminPassword : BaseEntity
{
    /// <summary>A 4096-bit RSA ciphertext is 512 bytes, 684 characters of base64.</summary>
    public const int MaxCiphertextLength = 1024;

    /// <summary>More Pending rows than this and the escrow is refused: an agent that keeps escrowing without ever
    /// reporting is broken, and must not fill the table.</summary>
    public const int MaxPendingPerHost = 3;

    /// <summary>The host this was escrowed for, or null once the host's record was deleted. The row is kept either way.</summary>
    public Guid? HostId { get; private set; }

    /// <summary>The agent's serial number, the certificate CN <c>[RequireAgentIdentity]</c> has checked. How an agent's report
    /// finds its rows, so a machine removed and enrolled again picks them back up.</summary>
    public string SerialNumber { get; private set; } = default!;

    public string Hostname { get; private set; } = default!;

    /// <summary>When the host's removal was requested: starts the retention clock. Cleared by <see cref="Relink"/>.</summary>
    public DateTimeOffset? HostRemovedUtc { get; private set; }

    /// <summary>A Guid the agent made, echoed back when it reports having set the password.</summary>
    public Guid GenerationId { get; private set; }

    public string AccountName { get; private set; } = default!;

    public string KeyVersion { get; private set; } = default!;

    /// <summary>Base64 RSA-OAEP ciphertext.</summary>
    public string Ciphertext { get; private set; } = default!;

    public LocalAdminPasswordStatus Status { get; private set; }

    public DateTimeOffset? ConfirmedUtc { get; private set; }

    private LocalAdminPassword()
    {
    }

    public const int MaxSerialNumberLength = 100;
    public const int MaxHostnameLength = 255;

    public static LocalAdminPassword Escrow(
        Guid hostId, string serialNumber, string hostname, Guid generationId, string accountName, string keyVersion, string ciphertext) =>
        new()
        {
            HostId = hostId,
            SerialNumber = serialNumber,
            Hostname = hostname,
            GenerationId = generationId,
            AccountName = accountName,
            KeyVersion = keyVersion,
            Ciphertext = ciphertext,
            Status = LocalAdminPasswordStatus.Pending,
        };

    public void Promote(DateTimeOffset now)
    {
        Status = LocalAdminPasswordStatus.Current;
        ConfirmedUtc = now;
        MarkUpdated();
    }

    public void Demote()
    {
        Status = LocalAdminPasswordStatus.Previous;
        MarkUpdated();
    }

    /// <summary>The machine is a host again (removed and enrolled again, or the host row was replaced): points the row at it.</summary>
    public void Relink(Guid hostId, string hostname)
    {
        HostId = hostId;
        Hostname = hostname;
        HostRemovedUtc = null;
        MarkUpdated();
    }

    /// <summary>The host's removal was requested: the retention clock starts.</summary>
    public void HostRemoved(DateTimeOffset now)
    {
        HostRemovedUtc ??= now;
        MarkUpdated();
    }

    /// <summary>Whether retention may delete it: a removed host's row 12 months on, or an orphan (host record gone with no
    /// removal stamp, as after a name claim) that has not been touched for as long.</summary>
    public bool IsExpired(DateTimeOffset cutoff) =>
        HostRemovedUtc < cutoff || (HostId is null && HostRemovedUtc is null && (UpdatedAtUtc ?? CreatedAtUtc) < cutoff);
}
