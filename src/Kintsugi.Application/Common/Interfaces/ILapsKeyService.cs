namespace Kintsugi.Application.Common.Interfaces;

/// <summary>A KMS key version's public half and the algorithm it was created with.</summary>
public sealed record LapsPublicKey(string Pem, string Algorithm);

/// <summary>
/// The cloud key that local-administrator passwords are encrypted to (IP-1272). The agents encrypt with plain RSA-OAEP
/// (SHA-256) against the public key, which AWS KMS and Azure Key Vault also decrypt; only the implementation behind this
/// interface is Google-specific (<c>GcpKmsLapsKeyService</c>). Tests use a fake: no test calls a real KMS.
/// </summary>
public interface ILapsKeyService
{
    /// <summary>The key version's public key (SPKI PEM) and algorithm.</summary>
    /// <exception cref="Exceptions.ExternalServiceException">No key service is available (no credentials, as under
    /// <c>docker compose</c>), or it refused: the message says which, never a secret.</exception>
    Task<LapsPublicKey> GetPublicKeyAsync(string keyVersion, CancellationToken cancellationToken);

    /// <summary>Decrypts one ciphertext with the private half, which never leaves the key service. Each call is a
    /// Cloud Audit Logs entry. The plaintext is the password as UTF-8.</summary>
    /// <exception cref="Exceptions.ExternalServiceException">As for <see cref="GetPublicKeyAsync"/>.</exception>
    Task<string> DecryptAsync(string keyVersion, byte[] ciphertext, CancellationToken cancellationToken);
}
