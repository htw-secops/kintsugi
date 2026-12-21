using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Pkix;
using Org.BouncyCastle.Security;
using Certificate = Org.BouncyCastle.X509.X509Certificate;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>Verify the Marketplace signing path offline. Linux's system chain builder cannot
/// process the critical Microsoft Application Policies extension on Store certificates.
/// A PKIX checker handles that extension explicitly on every platform.</summary>
internal static class WingetSignerPolicy
{
    // SHA-256 of https://www.microsoft.com/pki/certs/MicMarPCA2011_2011-03-28.crt.
    private const string MarketplacePca = "5A9D217E71180301A044E4CFBDE431FDF4C1CFC998B1B6343B5A10AA9E4CDE98";
    private const string Microsoft = "Microsoft Corporation";

    internal static void Verify(X509Certificate2 signer, X509Certificate2Collection certificates, DateTimeOffset now)
    {
        // The leaf and the issuing CA rotate. Only the pinned Marketplace PCA is a trust anchor.
        var anchor = certificates.SingleOrDefault(c => c.GetCertHashString(HashAlgorithmName.SHA256) == MarketplacePca);
        var issuer = certificates.SingleOrDefault(c => c.SubjectName.RawData.AsSpan().SequenceEqual(signer.IssuerName.RawData));
        if (anchor == null || issuer == null)
            throw new CryptographicException("Missing WinGet Marketplace certificate path.");
        ValidatePath(signer, issuer, anchor, now);
    }

    internal static void ValidatePath(X509Certificate2 signer, X509Certificate2 issuer, X509Certificate2 anchor,
        DateTimeOffset now)
    {
        var identity = signer.SubjectName.EnumerateRelativeDistinguishedNames().ToArray();
        if (identity.Any(r => r.HasMultipleElements) ||
            !identity.Where(r => r.GetSingleElementType().Value == "2.5.4.3")
                .Select(r => r.GetSingleElementValue()).SequenceEqual([Microsoft]) ||
            !identity.Where(r => r.GetSingleElementType().Value == "2.5.4.10")
                .Select(r => r.GetSingleElementValue()).SequenceEqual([Microsoft]))
            throw new CryptographicException("Unexpected WinGet signer identity.");

        try
        {
            var pca = DotNetUtilities.FromX509Certificate(anchor);
            pca.CheckValidity(now.UtcDateTime);
            var leaf = DotNetUtilities.FromX509Certificate(signer);
            var ca = DotNetUtilities.FromX509Certificate(issuer);
            if (leaf.GetBasicConstraints() >= 0 || ca.GetBasicConstraints() < 0 ||
                !leaf.IssuerDN.Equivalent(ca.SubjectDN) || !ca.IssuerDN.Equivalent(pca.SubjectDN))
                throw new CryptographicException("Unexpected Marketplace certificate path.");
            var path = new PkixCertPath([leaf, ca]);
            var parameters = new PkixParameters(new HashSet<TrustAnchor> { new(pca, null) })
            {
                Date = now.UtcDateTime,
                // As for the CMS check, verification has no network access to URLs from the archive.
                IsRevocationEnabled = false
            };
            parameters.AddCertPathChecker(new MarketplacePolicies(leaf));
            new PkixCertPathValidator().Validate(path, parameters);
        }
        catch (Exception ex) when (ex is GeneralSecurityException or ArgumentException or IOException)
        {
            throw new CryptographicException("Invalid WinGet Marketplace signing path.", ex);
        }
    }

    private sealed class MarketplacePolicies(Certificate signer) : PkixCertPathChecker
    {
        private const string ApplicationPolicies = "1.3.6.1.4.1.311.21.10";
        private const string ExtendedKeyUsage = "2.5.29.37";
        private static readonly HashSet<string> Purposes =
            ["1.3.6.1.5.5.7.3.3", "1.3.6.1.4.1.311.76.3.1", "1.3.6.1.4.1.311.76.5.100"];

        public override bool IsForwardCheckingSupported() => false;
        public override void Init(bool forward)
        {
            if (forward) throw new NotSupportedException();
        }
        public override ISet<string> GetSupportedExtensions() => new HashSet<string> { ApplicationPolicies, ExtendedKeyUsage };
        public override object Clone() => new MarketplacePolicies(signer);

        public override void Check(Certificate certificate, ISet<string> unresolved)
        {
            if (certificate.SigAlgOid != "1.2.840.113549.1.1.11" || // sha256WithRSAEncryption
                certificate.GetPublicKey() is not RsaKeyParameters rsa ||
                rsa.Modulus.BitLength < 2048)
                throw new CryptographicException("Unexpected Marketplace signing algorithm.");
            if (!certificate.Equals(signer))
            {
                // The Marketplace issuing CA has no application constraints. Reject an
                // unfamiliar constrained CA because its permitted uses are unknown.
                if (certificate.GetExtendedKeyUsage() != null || certificate.GetExtension(new(ApplicationPolicies)) != null)
                    throw new CryptographicException("Unexpected Marketplace issuer policies.");
                return;
            }

            // Require an end-entity signing certificate with both critical purpose lists.
            // Microsoft encodes application policies as PolicyInformation sequences.
            var critical = certificate.GetCriticalExtensionOids();
            if (certificate.GetKeyUsage() is not [true, ..] ||
                !critical.Contains(ExtendedKeyUsage) || !critical.Contains(ApplicationPolicies))
                throw new CryptographicException("Missing Marketplace signing purposes.");
            var eku = certificate.GetExtendedKeyUsage();
            var policies = CertificatePolicies.GetInstance(certificate.GetExtensionParsedValue(new(ApplicationPolicies)))
                .GetPolicyInformation();
            if (eku.Count != Purposes.Count || !Purposes.SetEquals(eku.Select(id => id.Id)) ||
                policies.Length != Purposes.Count || policies.Any(p => p.PolicyQualifiers != null) ||
                !Purposes.SetEquals(policies.Select(p => p.PolicyIdentifier.Id)))
                throw new CryptographicException("Unexpected Marketplace application policies.");

            // PKIX still rejects any other unrecognised critical extension.
            unresolved.Remove(ApplicationPolicies);
            unresolved.Remove(ExtendedKeyUsage);
        }
    }
}
