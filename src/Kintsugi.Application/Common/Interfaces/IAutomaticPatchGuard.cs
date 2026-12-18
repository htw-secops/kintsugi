using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>For a vulnerability-triggered forced run only. Return the exact, verified CVE or
/// withhold the run. A second check at pickup must authorise the same CVE.</summary>
public interface IAutomaticPatchGuard
{
    // Set only by the authenticated CVE-specific admin command. Preserve the
    // selected CVE for pickup, even when an operator acts within the SLA.
    const string ManualKevRequester = "Kintsugi (administrator requested KEV remediation)";

    /// <summary>Verify the exact offered fix within a single reporting generation.
    /// Does not authorise an automatic run or start a new clock.</summary>
    Task<bool> HasVerifiedFixAsync(Host host, string name, string platform, InstallationPatchStatus? installation,
        string cve, KevReading reading, CancellationToken cancellationToken);

    /// <summary>Verified CVEs for the browser's own updater. No script or installer is served.</summary>
    Task<IReadOnlyList<string>> BrowserCvesAsync(Host host, string name, string version, string target,
        CancellationToken cancellationToken);

    Task<string?> ApproveAsync(Host host, string name, string platform, string requester,
        InstallationPatchStatus? installation, string? expectedCve, CancellationToken cancellationToken);
}
