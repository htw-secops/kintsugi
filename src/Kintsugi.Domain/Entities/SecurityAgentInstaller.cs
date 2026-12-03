using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One installer the vendor's API offers, and whether the server holds a verified copy of it. Installers come only
/// from the vendor's API: never from an upload, a URL in configuration or a file share. The server downloads a file once,
/// checks its SHA-256 against the one the API reported, and serves that copy to every device.
/// </summary>
public class SecurityAgentInstaller : BaseEntity
{
    public const int MaxFieldLength = 200;

    public string Provider { get; private set; } = default!;

    /// <summary>A <c>PlatformBucket</c> value.</summary>
    public string Platform { get; private set; } = default!;
    public string Version { get; private set; } = default!;

    /// <summary><c>exe</c>, <c>pkg</c>, <c>deb</c> or <c>rpm</c>.</summary>
    public string Kind { get; private set; } = default!;

    /// <summary>The vendor's file name, kept only for display: the stored file is named after its hash.</summary>
    public string FileName { get; private set; } = default!;

    /// <summary>What the vendor's API said the file's SHA-256 is. Lower-case hex.</summary>
    public string Sha256 { get; private set; } = default!;
    public long SizeBytes { get; private set; }

    /// <summary>True once the server holds a copy whose hash matched.</summary>
    public bool Cached { get; private set; }

    /// <summary>Set when a download did not match its hash. A rejected installer is never served again; a person has to look.</summary>
    public string? RejectedReason { get; private set; }

    public DateTimeOffset? CachedAtUtc { get; private set; }

    private SecurityAgentInstaller()
    {
    }

    public static SecurityAgentInstaller Create(string provider, string platform, string version, string kind, string fileName, string sha256, long sizeBytes)
    {
        if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit) || sizeBytes <= 0)
        {
            throw new DomainException("An installer needs a SHA-256 hash and a size.");
        }

        return new SecurityAgentInstaller
        {
            Provider = provider,
            Platform = platform,
            Version = version,
            Kind = kind,
            FileName = fileName.Length > MaxFieldLength ? fileName[..MaxFieldLength] : fileName,
            Sha256 = sha256.ToLowerInvariant(),
            SizeBytes = sizeBytes,
        };
    }

    public void MarkCached(DateTimeOffset now)
    {
        Cached = true;
        CachedAtUtc = now;
        RejectedReason = null;
        MarkUpdated();
    }

    public void Reject(string reason)
    {
        Cached = false;
        CachedAtUtc = null;
        RejectedReason = reason.Length > 500 ? reason[..500] : reason;
        MarkUpdated();
    }

    /// <summary>Forgets the stored copy, so the next run downloads and checks it again.</summary>
    public void Forget()
    {
        Cached = false;
        CachedAtUtc = null;
        MarkUpdated();
    }
}
