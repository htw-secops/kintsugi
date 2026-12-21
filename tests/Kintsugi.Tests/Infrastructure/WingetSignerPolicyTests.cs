using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.Tests.Infrastructure;

// A local, non-trusted test hierarchy. No live feed, signing keys or clock dependence.
public sealed class WingetSignerPolicyTests : IClassFixture<WingetSignerPolicyTests.Hierarchy>
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Identity = "CN=Microsoft Corporation, O=Microsoft Corporation, C=US";
    private const string ApplicationPolicies = "1.3.6.1.4.1.311.21.10";
    private static readonly string[] Purposes = ["1.3.6.1.5.5.7.3.3", "1.3.6.1.4.1.311.76.3.1", "1.3.6.1.4.1.311.76.5.100"];
    private readonly Hierarchy _path;

    public WingetSignerPolicyTests(Hierarchy path) => _path = path;

    public sealed class Hierarchy : IDisposable
    {
        private readonly RSA _anchorKey = RSA.Create(2048);
        private readonly RSA _issuerKey = RSA.Create(2048);
        private readonly RSA _leafKey = RSA.Create(2048);
        public X509Certificate2 Anchor { get; }
        public X509Certificate2 Issuer { get; }

        public Hierarchy()
        {
            var request = Request("CN=Test Marketplace PCA", _anchorKey, true);
            Anchor = request.CreateSelfSigned(Now.AddDays(-5), Now.AddDays(5));
            Issuer = MakeIssuer();
        }

        private static CertificateRequest Request(string name, RSA key, bool ca, bool sign = true)
        {
            var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(ca ? X509KeyUsageFlags.KeyCertSign :
                sign ? X509KeyUsageFlags.DigitalSignature : X509KeyUsageFlags.KeyEncipherment, true));
            return request;
        }

        public X509Certificate2 MakeIssuer(bool unknownCritical = false)
        {
            var request = Request("CN=Test Issuer", _issuerKey, true);
            if (unknownCritical) request.CertificateExtensions.Add(UnknownExtension());
            using var cert = request.Create(Anchor, Now.AddDays(-3), Now.AddDays(3), RandomNumberGenerator.GetBytes(16));
            return cert.CopyWithPrivateKey(_issuerKey);
        }

        private static X509Extension UnknownExtension() => new("1.3.6.1.4.1.32473.1", [5, 0], true);

        public X509Certificate2 Leaf(string variation = "", X509Certificate2? issuer = null)
        {
            var name = variation switch
            {
                "publisher" => "CN=Microsoft Corporation, O=Example, C=US",
                "common-name" => "CN=Example, O=Microsoft Corporation, C=US",
                _ => Identity
            };
            var request = Request(name, _leafKey, variation == "ca", variation != "usage");
            if (variation == "unknown") request.CertificateExtensions.Add(UnknownExtension());
            if (variation is not ("missing-eku" or "neither"))
            {
                var usage = new OidCollection();
                foreach (var purpose in Purposes.Skip(variation == "no-signing-eku" ? 1 : 0))
                    usage.Add(new Oid(purpose));
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usage, true));
            }
            if (variation is not ("missing-policy" or "neither"))
            {
                var asn = new AsnWriter(AsnEncodingRules.DER);
                using (asn.PushSequence())
                    foreach (var purpose in Purposes)
                    {
                        using var policy = asn.PushSequence();
                        asn.WriteObjectIdentifier(variation == "disagree" ? Purposes[1] : purpose);
                        if (variation == "qualified") { using var qualifiers = asn.PushSequence(); }
                    }
                request.CertificateExtensions.Add(new X509Extension(ApplicationPolicies,
                    variation == "malformed" ? [0x30, 0x02, 0x00] : asn.Encode(), variation != "noncritical"));
            }
            return request.Create(issuer ?? Issuer, Now.AddDays(-1), Now.AddDays(1), RandomNumberGenerator.GetBytes(16));
        }

        public void Dispose()
        {
            Issuer.Dispose();
            Anchor.Dispose();
            _leafKey.Dispose();
            _issuerKey.Dispose();
            _anchorKey.Dispose();
        }
    }

    [Fact]
    public void CriticalMicrosoftPoliciesAndMatchingCodeSigningUsageAreValidatedOnLinux()
    {
        using var leaf = _path.Leaf();
        WingetSignerPolicy.ValidatePath(leaf, _path.Issuer, _path.Anchor, Now);
        // The same syntactically valid chain must fail the production PCA pin.
        Assert.Throws<CryptographicException>(() => WingetSignerPolicy.Verify(leaf,
            new X509Certificate2Collection { leaf, _path.Issuer, _path.Anchor }, Now));
    }

    [Theory]
    [InlineData("missing-policy")]
    [InlineData("missing-eku")]
    [InlineData("neither")]
    [InlineData("no-signing-eku")]
    [InlineData("noncritical")]
    [InlineData("disagree")]
    [InlineData("qualified")]
    [InlineData("malformed")]
    [InlineData("unknown")]
    [InlineData("publisher")]
    [InlineData("common-name")]
    [InlineData("usage")]
    [InlineData("ca")]
    public void InvalidLeafCannotServeAsPackageProof(string variation)
    {
        using var leaf = _path.Leaf(variation);
        Reject(leaf, _path.Issuer, _path.Anchor, Now);
    }

    [Fact]
    public void CriticalExtensionsOnTheIssuerAreAlsoEnforced()
    {
        using var issuer = _path.MakeIssuer(unknownCritical: true);
        using var leaf = _path.Leaf(issuer: issuer);
        Reject(leaf, issuer, _path.Anchor, Now);
    }

    [Fact]
    public void TimeAndCertificateSignaturesRemainMandatory()
    {
        using var leaf = _path.Leaf();
        Reject(leaf, _path.Issuer, _path.Anchor, Now.AddDays(-2));
        Reject(leaf, _path.Issuer, _path.Anchor, Now.AddDays(2));
        using var unrelated = new Hierarchy();
        Reject(leaf, unrelated.Issuer, unrelated.Anchor, Now);
        Reject(leaf, _path.Issuer, unrelated.Anchor, Now);
    }

    private static void Reject(X509Certificate2 signer, X509Certificate2 issuer, X509Certificate2 anchor, DateTimeOffset now)
    {
        Assert.Throws<CryptographicException>(() => WingetSignerPolicy.ValidatePath(signer, issuer, anchor, now));
    }
}
