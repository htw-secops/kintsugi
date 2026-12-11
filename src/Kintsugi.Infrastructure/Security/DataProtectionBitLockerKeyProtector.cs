using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.Security;

/// <summary>
/// <see cref="IBitLockerKeyProtector"/> over ASP.NET Data Protection (IP-1158), with the key ring <c>Program.cs</c>
/// persists to <c>/data/dataprotection-keys</c>. Chosen over a dedicated key in a secret store (IP-1157) because every
/// operator already has this ring and it needs no new secret; IP-1161 backs it up apart from the database, which is what
/// makes it safe to depend on. Data Protection rotates its keys by itself and keeps the old ones to decrypt with, so
/// rotation needs nothing here.
/// </summary>
public class DataProtectionBitLockerKeyProtector : IBitLockerKeyProtector
{
    /// <summary>
    /// Fixed and versioned. A purpose string is part of the key derivation, so changing it makes every stored password
    /// undecryptable (which the escrow route would then heal by asking every live host again, and nothing would heal for a
    /// removed host). A new scheme gets <c>v2</c> beside this one, never an edit to it.
    /// </summary>
    public const string Purpose = "Kintsugi.BitLockerRecoveryKeys.v1";

    private readonly IDataProtector _protector;

    public DataProtectionBitLockerKeyProtector(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector(Purpose);
    }

    public string Protect(string recoveryPassword) => _protector.Protect(recoveryPassword);

    public bool TryUnprotect(string protectedPassword, out string recoveryPassword)
    {
        try
        {
            recoveryPassword = _protector.Unprotect(protectedPassword);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            recoveryPassword = string.Empty;
            return false;
        }
    }
}
