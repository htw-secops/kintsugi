using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton rules for installing a missing security agent. Nothing is installed until an administrator turns
/// <see cref="InstallsEnabled"/> on; turning it off is the kill switch, and stops every new install at once.
/// </summary>
/// <remarks>
/// <para>The sensor version is pinned here by a person, per platform. Kintsugi never picks "latest" and never
/// upgrades: upgrades stay with the vendor's own update policy, so the two tools never fight over versions. A
/// platform with no pinned version gets no installs.</para>
/// <para>There are no rollout rings in Kintsugi yet: every host that is missing the agent is eligible once installs
/// are on, and <see cref="MaxInstallsPerHour"/> is what stops a mistake reaching the whole fleet at once.</para>
/// <para>The provisioning token (Falcon installation tokens) is write-only, like every secret here: a blank value
/// keeps the stored one and it is never returned.</para>
/// </remarks>
public class SecurityAgentInstallPolicy : BaseEntity
{
    public const int DefaultMaxInstallsPerHour = 20;
    public const int MaxVersionLength = 64;
    public const int MaxTermsLength = 500;
    public const string DefaultExcludeTerms = "meeting room,boardroom";

    /// <summary>Which provider is installed. One at a time today; the id is a plain string so a new tool is a new value.</summary>
    public string Provider { get; private set; } = "crowdstrike_falcon";

    public bool InstallsEnabled { get; private set; }
    public int MaxInstallsPerHour { get; private set; } = DefaultMaxInstallsPerHour;
    public string? PinnedVersionWindows { get; private set; }
    public string? PinnedVersionMacOs { get; private set; }
    public string? PinnedVersionLinux { get; private set; }
    public string? ProvisioningToken { get; private set; }

    /// <summary>Comma-separated words. A host whose department, location or hostname contains one (ignoring case) is
    /// left alone. Servers are always left alone, whatever this says: they need a maintenance window and a separate decision.</summary>
    public string ExcludeTerms { get; private set; } = DefaultExcludeTerms;

    private SecurityAgentInstallPolicy()
    {
    }

    public static SecurityAgentInstallPolicy Create(
        string provider, bool enabled, int? maxPerHour, string? windows, string? macOs, string? linux, string? token, string? excludeTerms)
    {
        var policy = new SecurityAgentInstallPolicy();
        policy.Apply(provider, enabled, maxPerHour, windows, macOs, linux, token, excludeTerms);
        return policy;
    }

    public void Update(
        string provider, bool enabled, int? maxPerHour, string? windows, string? macOs, string? linux, string? token, string? excludeTerms)
    {
        Apply(provider, enabled, maxPerHour, windows, macOs, linux, token, excludeTerms);
        MarkUpdated();
    }

    public void ClearProvisioningToken()
    {
        ProvisioningToken = null;
        MarkUpdated();
    }

    /// <param name="platform">A <c>PlatformBucket</c> value.</param>
    public string? PinnedVersionFor(string platform) => platform switch
    {
        "Windows" => PinnedVersionWindows,
        "macOS" => PinnedVersionMacOs,
        "Linux" => PinnedVersionLinux,
        _ => null,
    };

    public IReadOnlyList<string> ExcludeTermList() =>
        ExcludeTerms.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void Apply(string provider, bool enabled, int? maxPerHour, string? windows, string? macOs, string? linux, string? token, string? excludeTerms)
    {
        if (string.IsNullOrWhiteSpace(provider) || provider.Length > HostSecurityAgent.MaxProviderLength)
        {
            throw new DomainException("A provider id is required.");
        }

        if (maxPerHour is not null)
        {
            if (maxPerHour < 1 || maxPerHour > 500)
            {
                throw new DomainException("The install limit must be between 1 and 500 per hour.");
            }

            MaxInstallsPerHour = maxPerHour.Value;
        }

        Provider = provider.Trim().ToLowerInvariant();
        PinnedVersionWindows = Version(windows);
        PinnedVersionMacOs = Version(macOs);
        PinnedVersionLinux = Version(linux);
        ProvisioningToken = string.IsNullOrWhiteSpace(token) ? ProvisioningToken : token.Trim();
        if (excludeTerms is not null)
        {
            var terms = excludeTerms.Trim();
            if (terms.Length > MaxTermsLength)
            {
                throw new DomainException($"The excluded words can be at most {MaxTermsLength} characters.");
            }

            ExcludeTerms = terms;
        }

        InstallsEnabled = enabled;
        if (InstallsEnabled && PinnedVersionWindows is null && PinnedVersionMacOs is null && PinnedVersionLinux is null)
        {
            throw new DomainException("Pin a sensor version for at least one platform before turning installs on.");
        }
    }

    private static string? Version(string? value)
    {
        var version = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (version is null)
        {
            return null;
        }

        // The version goes into a vendor API filter, so only the characters a version holds are accepted.
        if (version.Length > MaxVersionLength || !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
        {
            throw new DomainException("A pinned version can only hold letters, digits, dots, dashes and underscores.");
        }

        return version;
    }
}
