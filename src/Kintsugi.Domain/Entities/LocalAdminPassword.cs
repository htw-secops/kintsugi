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

    public Guid HostId { get; private set; }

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

    public static LocalAdminPassword Escrow(Guid hostId, Guid generationId, string accountName, string keyVersion, string ciphertext) =>
        new()
        {
            HostId = hostId,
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
}
