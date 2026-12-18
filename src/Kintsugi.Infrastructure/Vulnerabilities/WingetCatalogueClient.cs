using System.Formats.Asn1;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Xml;
using System.Xml.Linq;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>Fetch a single public package directory, independently of the installed
/// inventory. Never execute or install the MSIX. Authenticate the block map and both
/// consumed files before opening the database, including on non-Windows servers.</summary>
public sealed class WingetCatalogueClient(HttpClient http, TimeProvider time)
{
    private const string Source = "https://cdn.winget.microsoft.com/cache/source2.msix";
    private const int DownloadLimit = 12 * 1024 * 1024;
    private const int DatabaseLimit = 32 * 1024 * 1024;
    // SHA-256 of https://www.microsoft.com/pki/certs/MicMarPCA2011_2011-03-28.crt.
    // The Marketplace PCA issues the store chain. The leaf rotates every few days.
    private const string MarketplacePca = "5A9D217E71180301A044E4CFBDE431FDF4C1CFC998B1B6343B5A10AA9E4CDE98";

    public async Task<WingetCatalogue> ReadAsync(CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = budget.Token;
        using var response = await http.GetAsync(Source, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != System.Net.HttpStatusCode.OK ||
            response.Content.Headers.ContentLength is <= 0 or > DownloadLimit)
            throw new InvalidDataException("Unexpected WinGet catalogue response.");
        await response.Content.LoadIntoBufferAsync(DownloadLimit, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (archive.Entries.Count is < 4 or > 128) throw new InvalidDataException();
        var signature = Read(archive, "AppxSignature.p7x", 128 * 1024);
        var blockMap = Read(archive, "AppxBlockMap.xml", 256 * 1024);
        var now = time.GetUtcNow();
        VerifyBlockMap(signature, blockMap, now);
        var map = Xml(blockMap);
        var manifest = Read(archive, "AppxManifest.xml", 64 * 1024);
        VerifyFile(map, "AppxManifest.xml", manifest);
        var identity = Xml(manifest).Elements(XName.Get("Identity",
            "http://schemas.microsoft.com/appx/manifest/foundation/windows10")).Single();
        if ((string?)identity.Attribute("Name") != "Microsoft.Winget.Source" ||
            (string?)identity.Attribute("Publisher") != "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US")
            throw new InvalidDataException("Unexpected WinGet source package.");
        var bytes = Read(archive, "Public/index.db", DatabaseLimit);
        VerifyFile(map, @"Public\index.db", bytes);
        ct.ThrowIfCancellationRequested();

        // Use one private, server-selected filename. No extraction paths, sidecars
        // or writable connections from the archive, and no retained pooled handle.
        var directory = Directory.CreateTempSubdirectory("kintsugi-winget-");
        var file = Path.Combine(directory.FullName, "index.db");
        try
        {
            await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await output.WriteAsync(bytes, ct);
            return WingetCatalogue.Load(file, now, ct);
        }
        finally
        {
            File.Delete(file);
            directory.Delete();
        }
    }

    private static byte[] Read(ZipArchive archive, string name, int limit)
    {
        var entry = archive.Entries.Single(e => e.FullName == name);
        if (entry.Length <= 0 || entry.Length > limit) throw new InvalidDataException();
        using var input = entry.Open();
        var bytes = new byte[(int)entry.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException();
        return bytes;
    }

    private static XElement Xml(byte[] bytes)
    {
        using var input = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = bytes.Length
        });
        return XElement.Load(reader);
    }

    internal static void VerifyFile(XElement map, string name, ReadOnlySpan<byte> data)
    {
        XNamespace ns = "http://schemas.microsoft.com/appx/2010/blockmap";
        if (map.Name != ns + "BlockMap" || (string?)map.Attribute("HashMethod") != "http://www.w3.org/2001/04/xmlenc#sha256")
            throw new InvalidDataException();
        var file = map.Elements(ns + "File").Single(e => (string?)e.Attribute("Name") == name);
        if ((long?)file.Attribute("Size") != data.Length) throw new InvalidDataException();
        foreach (var block in file.Elements(ns + "Block"))
        {
            if (data.IsEmpty) throw new InvalidDataException();
            var length = Math.Min(65536, data.Length);
            var digest = Convert.ToBase64String(SHA256.HashData(data[..length]));
            if (digest != (string?)block.Attribute("Hash")) throw new InvalidDataException("Invalid WinGet block digest.");
            data = data[length..];
        }
        if (!data.IsEmpty) throw new InvalidDataException("Incomplete WinGet block map.");
    }

    private static void VerifyBlockMap(byte[] signature, byte[] map, DateTimeOffset now)
    {
        if (!signature.AsSpan().StartsWith("PKCX"u8)) throw new InvalidDataException();
        var cms = new SignedCms();
        cms.Decode(signature.AsSpan(4));
        const string sha256 = "2.16.840.1.101.3.4.2.1";
        if (cms.SignerInfos.Count != 1 || cms.SignerInfos[0].DigestAlgorithm.Value != sha256 ||
            cms.SignerInfos[0].Certificate is not { } signer ||
            cms.ContentInfo.ContentType.Value != "1.3.6.1.4.1.311.2.1.4")
            throw new CryptographicException();
        cms.CheckSignature(verifySignatureOnly: true);

        // The public OS trust store need not contain Microsoft's Windows-only root.
        // Only a verified chain through the pinned PCA and a Microsoft leaf can pass.
        using var chain = new X509Chain();
        var policy = chain.ChainPolicy;
        policy.ExtraStore.AddRange(cms.Certificates);
        policy.VerificationTime = now.UtcDateTime;
        policy.DisableCertificateDownloads = true;
        policy.RevocationMode = X509RevocationMode.NoCheck;
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.3"));
        policy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        if (!chain.Build(signer) || !chain.ChainElements.Cast<X509ChainElement>().Skip(1).Any(e =>
                e.Certificate.GetCertHashString(HashAlgorithmName.SHA256) == MarketplacePca) ||
            signer.GetNameInfo(X509NameType.SimpleName, false) != "Microsoft Corporation" ||
            !signer.SubjectName.EnumerateRelativeDistinguishedNames().Any(r => !r.HasMultipleElements &&
                r.GetSingleElementType().Value == "2.5.4.10" && r.GetSingleElementValue() == "Microsoft Corporation"))
            throw new CryptographicException("Untrusted WinGet catalogue signer.");

        // The signed SpcIndirectDataContent binds the AXBM digest to these exact
        // block map bytes. Only read entries individually verified against that map.
        var content = new AsnReader(cms.ContentInfo.Content, AsnEncodingRules.DER);
        var indirect = content.ReadSequence();
        content.ThrowIfNotEmpty();
        if (indirect.ReadSequence().ReadObjectIdentifier() != "1.3.6.1.4.1.311.2.1.30") throw new InvalidDataException();
        var digest = indirect.ReadSequence();
        indirect.ThrowIfNotEmpty();
        if (digest.ReadSequence().ReadObjectIdentifier() != sha256) throw new InvalidDataException();
        var fields = digest.ReadOctetString().AsSpan();
        digest.ThrowIfNotEmpty();
        if (fields.Length is not (148 or 184) || !fields.StartsWith("APPXAXPC"u8) ||
            !fields[40..].StartsWith("AXCD"u8) || !fields[76..].StartsWith("AXCT"u8) ||
            !fields[112..].StartsWith("AXBM"u8) || !fields.Slice(116, 32).SequenceEqual(SHA256.HashData(map)))
            throw new CryptographicException("Unverified WinGet block map.");
    }
}
