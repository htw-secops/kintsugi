using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton: the fleet's local-administrator (LAPS) policy (IP-1272). See "Local administrator passwords" in src/CLAUDE.md.
/// </summary>
/// <remarks>
/// What an agent acts on (<see cref="AccountName"/>, <see cref="RetireAccounts"/>, <see cref="AllowRetire"/>,
/// <see cref="KmsKeyVersion"/>, <see cref="PublicKeyPem"/>) is signed by the artifact signing key on every save
/// (<see cref="PolicySignature"/>, over <see cref="CanonicalTextFor"/>). Without that a database edit could swap in an
/// attacker's public key and receive every future password, or name a person's account for rotation or deletion: an agent
/// that cannot verify the signature does nothing.
/// </remarks>
public class LapsSettings : BaseEntity
{
    public const int DefaultRotateAfterDays = 30;
    public const int MinRotateAfterDays = 1;
    public const int MaxRotateAfterDays = 365;
    public const int DefaultRotateAfterRevealHours = 24;
    public const int MinRotateAfterRevealHours = 1;
    public const int MaxRotateAfterRevealHours = 168;
    public const int MaxRetireAccounts = 10;
    public const int MaxPilotHosts = 500;
    public const int MaxKmsKeyVersionLength = 300;
    public const int MaxPublicKeyPemLength = 2000;
    public const int MaxUpdatedByLength = 200;

    /// <summary>The version label the signed text starts with. A change to the text's shape is a v2 beside it.</summary>
    public const string CanonicalPrefix = "kintsugi-laps-v1";

    /// <summary>Names a managed or retired account may never have: the built-ins on either OS. The agents compile in a
    /// longer list of their own (they never touch RID/UID below 1000); this one keeps a typo out of the settings.</summary>
    public static readonly IReadOnlySet<string> RefusedNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "administrator", "guest", "root", "defaultaccount", "wdagutilityaccount",
    };

    /// <summary>The key algorithms an agent can encrypt to: plain RSA-OAEP with SHA-256, which Cloud KMS, AWS KMS and
    /// Azure Key Vault all decrypt.</summary>
    public static readonly IReadOnlySet<string> AllowedKeyAlgorithms = new HashSet<string>(StringComparer.Ordinal)
    {
        "RSA_DECRYPT_OAEP_3072_SHA256", "RSA_DECRYPT_OAEP_4096_SHA256",
    };

    private static readonly Regex AccountNamePattern = new("^[a-z_][a-z0-9_-]{0,19}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex KeyVersionPattern = new(
        @"^projects/[A-Za-z0-9_-]+/locations/[A-Za-z0-9_-]+/keyRings/[A-Za-z0-9_-]+/cryptoKeys/[A-Za-z0-9_-]+/cryptoKeyVersions/[0-9]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public LapsMode Mode { get; private set; } = LapsMode.Off;

    public List<Guid> PilotHostIds { get; private set; } = [];

    /// <summary>The managed local administrator: 1 to 20 characters, created if missing.</summary>
    public string AccountName { get; private set; } = string.Empty;

    /// <summary>Legacy shared administrators the Windows agent may delete, behind <see cref="AllowRetire"/> and every
    /// guard in the agent (slice 4). At most <see cref="MaxRetireAccounts"/>.</summary>
    public List<string> RetireAccounts { get; private set; } = [];

    /// <summary>The kill switch for deletion. False until an administrator turns it on after the pilot.</summary>
    public bool AllowRetire { get; private set; }

    public int RotateAfterDays { get; private set; } = DefaultRotateAfterDays;

    public int RotateAfterRevealHours { get; private set; } = DefaultRotateAfterRevealHours;

    /// <summary>The full <c>.../cryptoKeyVersions/N</c> resource name agents encrypt to.</summary>
    public string KmsKeyVersion { get; private set; } = string.Empty;

    /// <summary>The key's public half (SPKI PEM), fetched from KMS when <see cref="KmsKeyVersion"/> was saved.</summary>
    public string PublicKeyPem { get; private set; } = string.Empty;

    /// <summary>The KMS algorithm that was fetched with the key, kept to show beside it.</summary>
    public string KeyAlgorithm { get; private set; } = string.Empty;

    /// <summary>Base64 signature over <see cref="CanonicalText"/>; empty until a policy is complete.</summary>
    public string PolicySignature { get; private set; } = string.Empty;

    public string? UpdatedBy { get; private set; }

    public DateTimeOffset? UpdatedUtc { get; private set; }

    private LapsSettings()
    {
    }

    /// <summary>What applies until an administrator saves something. Not stored.</summary>
    public static LapsSettings Defaults() => new();

    public static LapsSettings Create() => new();

    public static bool IsValidAccountName(string? name) =>
        name is not null && AccountNamePattern.IsMatch(name) && !RefusedNames.Contains(name);

    public static bool IsValidKeyVersion(string? name) =>
        name is not null && name.Length <= MaxKmsKeyVersionLength && KeyVersionPattern.IsMatch(name);

    /// <summary>
    /// The text the policy signature covers, pinned by test vectors in C# and both agents:
    /// <c>"kintsugi-laps-v1\n" + account + "\n" + ("1"|"0" for allowRetire) + "\n" + retire names lower-cased, sorted
    /// ordinally, joined "," + "\n" + keyVersion + "\n" + publicKeyPem</c>. The PEM has CRLF turned into LF and trailing
    /// line breaks removed, so the text does not depend on how the PEM travelled.
    /// </summary>
    public static string CanonicalTextFor(
        string accountName, bool allowRetire, IEnumerable<string> retireAccounts, string keyVersion, string publicKeyPem)
    {
        var retire = string.Join(',', retireAccounts.Select(n => n.ToLowerInvariant()).OrderBy(n => n, StringComparer.Ordinal));
        var pem = publicKeyPem.Replace("\r\n", "\n").TrimEnd('\n', '\r');
        return CanonicalPrefix + "\n" + accountName + "\n" + (allowRetire ? "1" : "0") + "\n" + retire + "\n" + keyVersion + "\n" + pem;
    }

    public string CanonicalText() => CanonicalTextFor(AccountName, AllowRetire, RetireAccounts, KmsKeyVersion, PublicKeyPem);

    /// <summary>Whether a signed policy can be built: the account, key version and public key are all set.</summary>
    public bool HasCompletePolicy =>
        AccountName.Length > 0 && KmsKeyVersion.Length > 0 && PublicKeyPem.Length > 0;

    /// <summary>What a Mode other than Off still needs, named for the validator's message. Empty when nothing is missing.</summary>
    public static IReadOnlyList<string> MissingForEnabled(string accountName, string keyVersion, string publicKeyPem, string signature)
    {
        var missing = new List<string>();
        if (accountName.Length == 0)
        {
            missing.Add("the account name");
        }

        if (keyVersion.Length == 0)
        {
            missing.Add("the KMS key version");
        }

        if (publicKeyPem.Length == 0)
        {
            missing.Add("the key's public key");
        }

        if (signature.Length == 0)
        {
            missing.Add("the policy signature");
        }

        return missing;
    }

    /// <summary>
    /// Whether the rotation applies to <paramref name="hostId"/>. Whether the host is a workstation is the agent's call
    /// (it reports <c>not-eligible</c>); this is only the fleet switch.
    /// </summary>
    public bool Covers(Guid hostId) => Mode switch
    {
        LapsMode.All => true,
        LapsMode.Pilot => PilotHostIds.Contains(hostId),
        _ => false,
    };

    /// <summary>The SHA-256 of the public key's SubjectPublicKeyInfo, shown beside the key version so an administrator can
    /// compare it with what KMS reports. Empty when there is no key.</summary>
    public string KeyFingerprint => FingerprintOf(PublicKeyPem);

    public static string FingerprintOf(string publicKeyPem)
    {
        if (publicKeyPem.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            var der = Convert.FromBase64String(string.Concat(publicKeyPem
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(l => !l.StartsWith("-----", StringComparison.Ordinal))));
            return "sha256:" + Convert.ToHexString(SHA256.HashData(der)).ToLowerInvariant();
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Replaces the policy. <paramref name="signature"/> is the artifact signature over
    /// <see cref="CanonicalTextFor"/> of what is being saved, made by the handler; empty when the policy is incomplete.
    /// </summary>
    public void Apply(
        LapsMode mode,
        IEnumerable<Guid> pilotHostIds,
        string accountName,
        IEnumerable<string> retireAccounts,
        bool allowRetire,
        int rotateAfterDays,
        int rotateAfterRevealHours,
        string kmsKeyVersion,
        string publicKeyPem,
        string keyAlgorithm,
        string signature,
        string updatedBy,
        DateTimeOffset now)
    {
        accountName = accountName.Trim();
        var retire = retireAccounts.Select(n => n.Trim().ToLowerInvariant()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var pilot = pilotHostIds.Distinct().ToList();

        if (accountName.Length > 0 && !IsValidAccountName(accountName))
        {
            throw new DomainException(
                "The account name must be 1 to 20 lower-case letters, digits, '_' or '-', start with a letter or '_', and not be a built-in account.");
        }

        if (retire.Count > MaxRetireAccounts)
        {
            throw new DomainException($"At most {MaxRetireAccounts} accounts can be on the retire list.");
        }

        foreach (var name in retire)
        {
            if (!IsValidAccountName(name))
            {
                throw new DomainException("Every name on the retire list must follow the account-name rule and not be a built-in account.");
            }

            if (name == accountName)
            {
                throw new DomainException("The retire list must not include the managed account.");
            }
        }

        if (pilot.Count > MaxPilotHosts)
        {
            throw new DomainException($"At most {MaxPilotHosts} pilot hosts.");
        }

        if (rotateAfterDays is < MinRotateAfterDays or > MaxRotateAfterDays)
        {
            throw new DomainException($"Rotate after must be between {MinRotateAfterDays} and {MaxRotateAfterDays} days.");
        }

        if (rotateAfterRevealHours is < MinRotateAfterRevealHours or > MaxRotateAfterRevealHours)
        {
            throw new DomainException($"Rotate after a reveal must be between {MinRotateAfterRevealHours} and {MaxRotateAfterRevealHours} hours.");
        }

        if (mode != LapsMode.Off)
        {
            var missing = MissingForEnabled(accountName, kmsKeyVersion, publicKeyPem, signature);
            if (missing.Count > 0)
            {
                throw new DomainException($"Local admin rotation cannot leave Off until {string.Join(", ", missing)} {(missing.Count == 1 ? "is" : "are")} set.");
            }
        }

        Mode = mode;
        PilotHostIds = pilot;
        AccountName = accountName;
        RetireAccounts = retire;
        AllowRetire = allowRetire;
        RotateAfterDays = rotateAfterDays;
        RotateAfterRevealHours = rotateAfterRevealHours;
        KmsKeyVersion = kmsKeyVersion;
        PublicKeyPem = publicKeyPem;
        KeyAlgorithm = keyAlgorithm;
        PolicySignature = signature;
        UpdatedBy = updatedBy.Length > MaxUpdatedByLength ? updatedBy[..MaxUpdatedByLength] : updatedBy;
        UpdatedUtc = now;
        MarkUpdated();
    }

    /// <summary>The bytes of <see cref="CanonicalText"/>, for tests that pin the vectors.</summary>
    public byte[] CanonicalBytes() => Encoding.UTF8.GetBytes(CanonicalText());
}
