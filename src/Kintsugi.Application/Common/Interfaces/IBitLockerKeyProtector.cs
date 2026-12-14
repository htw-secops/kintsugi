namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// Encrypts and decrypts escrowed BitLocker recovery passwords (IP-1158). Implemented in Infrastructure over ASP.NET Data
/// Protection with a fixed, versioned purpose string, so the key ring Kintsugi already persists (the
/// <c>dataprotection-keys</c> volume, backed up by IP-1161) is what protects them. Losing that ring makes every stored
/// password undecryptable, which is why <see cref="TryUnprotect"/> answers false rather than throwing: the escrow route
/// then asks the agent to send that key again.
/// </summary>
public interface IBitLockerKeyProtector
{
    string Protect(string recoveryPassword);

    /// <summary>False when the stored text cannot be decrypted with the current key ring: a lost or replaced ring, or a
    /// row that was not written by <see cref="Protect"/>.</summary>
    bool TryUnprotect(string protectedPassword, out string recoveryPassword);
}
