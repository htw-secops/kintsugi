using System.Text;
using Google.Cloud.Kms.V1;
using Google.Protobuf;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.Laps;

/// <summary>
/// <see cref="ILapsKeyService"/> on Cloud KMS (IP-1272), with application default credentials: workload identity on GKE, and
/// nothing at all under <c>docker compose</c>, where every call then fails with a message saying so. Both directions use
/// KMS's CRC32C fields, so a corrupted public key or plaintext is refused rather than used.
/// </summary>
/// <remarks>
/// The key is <c>ASYMMETRIC_DECRYPT</c>, <c>RSA_DECRYPT_OAEP_3072_SHA256</c> (HSM). The service account needs
/// <c>cloudkms.cryptoKeyDecrypter</c> and <c>cloudkms.publicKeyViewer</c> on that key and nothing else; the Terraform is in
/// kintsugi-deploy, not here. No message names a credential or a secret.
/// </remarks>
public class GcpKmsLapsKeyService : ILapsKeyService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private KeyManagementServiceClient? _client;

    public async Task<LapsPublicKey> GetPublicKeyAsync(string keyVersion, CancellationToken cancellationToken)
    {
        var client = await ClientAsync(cancellationToken);
        try
        {
            var key = await client.GetPublicKeyAsync(new GetPublicKeyRequest { Name = keyVersion }, cancellationToken);
            var pem = key.Pem;
            if (key.PemCrc32C is null || (long)Crc32C.Compute(Encoding.UTF8.GetBytes(pem)) != key.PemCrc32C.Value)
            {
                throw new ExternalServiceException("The public key KMS returned failed its integrity check. Try again.");
            }

            return new LapsPublicKey(pem, key.Algorithm.ToString());
        }
        catch (Grpc.Core.RpcException ex)
        {
            throw Refused(ex);
        }
    }

    public async Task<string> DecryptAsync(string keyVersion, byte[] ciphertext, CancellationToken cancellationToken)
    {
        var client = await ClientAsync(cancellationToken);
        try
        {
            var response = await client.AsymmetricDecryptAsync(
                new AsymmetricDecryptRequest
                {
                    Name = keyVersion,
                    Ciphertext = ByteString.CopyFrom(ciphertext),
                    CiphertextCrc32C = (long)Crc32C.Compute(ciphertext),
                },
                cancellationToken);

            var plaintext = response.Plaintext.ToByteArray();
            if (!response.VerifiedCiphertextCrc32C || (long)Crc32C.Compute(plaintext) != response.PlaintextCrc32C)
            {
                throw new ExternalServiceException("KMS decrypted the password but it failed its integrity check. Try again.");
            }

            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Grpc.Core.RpcException ex)
        {
            throw Refused(ex);
        }
    }

    private async Task<KeyManagementServiceClient> ClientAsync(CancellationToken cancellationToken)
    {
        if (_client is not null)
        {
            return _client;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _client ??= await new KeyManagementServiceClientBuilder().BuildAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // No application default credentials: the normal state of a developer's docker compose.
            throw new ExternalServiceException(
                "No Cloud KMS credentials are available to this server (workload identity is not set up here), so local admin keys cannot be used.");
        }
        finally
        {
            _gate.Release();
        }
    }

    // The gRPC status and its description only: Google's text names the resource and the missing permission, never a credential.
    private static ExternalServiceException Refused(Grpc.Core.RpcException ex) =>
        new($"Cloud KMS refused the request ({ex.StatusCode}). Check the key version and the server's KMS permissions.");
}

/// <summary>CRC32C (Castagnoli), which KMS's integrity fields use. Software table; the inputs are a few hundred bytes.</summary>
internal static class Crc32C
{
    private static readonly uint[] Table = Build();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] Build()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (c >> 1) ^ 0x82F63B78u : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }
}
