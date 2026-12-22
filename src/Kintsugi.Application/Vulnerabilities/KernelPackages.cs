using System.Text.RegularExpressions;

namespace Kintsugi.Application.Vulnerabilities;

/// <summary>
/// Which installed Linux kernel packages are "installed, not running" (IP-1340). A host that boots a fixed kernel can still have
/// older kernels on disk, and each of those packages carries its own open KEVs; counting them reports exposure the host is not
/// running. The agent reports the running kernel (<c>uname -r</c>); a kernel package whose version's ABI differs from it is not
/// counted. An unknown running kernel, or a version this cannot read, is counted as before: only a certain "not running" removes
/// a finding.
/// </summary>
public static partial class KernelPackages
{
    /// <summary>The names the agent reports for kernel packages: sources and binaries, whichever it sends.</summary>
    private static readonly string[] Prefixes =
        ["linux-hwe", "linux-oem", "linux-signed", "linux-meta", "linux-image-", "linux-modules-", "linux-headers-"];

    public static bool IsKernelPackage(string? name) =>
        name is not null && (name == "linux" || Prefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)));

    /// <summary>The ABI of a kernel package version or a running release: "6.8.0-138" from "6.8.0-138.150~22.04.1",
    /// "6.8.0-138-generic" and the meta package's "6.8.0.138.150". Null when it cannot be read.</summary>
    public static string? Abi(string? versionOrRelease)
    {
        var match = versionOrRelease is null ? null : AbiPattern().Match(versionOrRelease.Trim());
        return match is { Success: true } ? $"{match.Groups[1].Value}.{match.Groups[2].Value}.{match.Groups[3].Value}-{match.Groups[4].Value}" : null;
    }

    /// <summary>True only when <paramref name="name"/> is a kernel package, the running kernel is known, and both ABIs are readable
    /// and different.</summary>
    public static bool IsInstalledNotRunning(string? name, string? version, string? runningKernel)
    {
        if (!IsKernelPackage(name) || Abi(runningKernel) is not { } running || Abi(version) is not { } installed)
        {
            return false;
        }

        return !string.Equals(running, installed, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether to hide the package: <see cref="IsInstalledNotRunning"/>, **and** some installed kernel package's version carries
    /// the running kernel's ABI (<paramref name="installedKernelVersions"/>). The agent reports source packages, and a source's
    /// version need not carry the ABI at all: Debian 12's source <c>linux</c> is "6.1.119-1" while the running kernel is
    /// 6.1.0-28-amd64, so the two never match and every kernel finding, the running kernel's included, would be hidden. Hiding
    /// is only safe once the running kernel is seen in this host's own packages; otherwise every kernel package is counted.
    /// </summary>
    public static bool IsHidden(string? name, string? version, string? runningKernel, IEnumerable<string?> installedKernelVersions) =>
        IsInstalledNotRunning(name, version, runningKernel) && CarriesRunningAbi(runningKernel, installedKernelVersions);

    /// <summary>True when any of the versions has the running kernel's ABI.</summary>
    public static bool CarriesRunningAbi(string? runningKernel, IEnumerable<string?> installedKernelVersions) =>
        Abi(runningKernel) is { } running && installedKernelVersions.Any(v => string.Equals(Abi(v), running, StringComparison.Ordinal));

    [GeneratedRegex(@"^(\d+)\.(\d+)\.(\d+)[-.](\d+)(?![0-9A-Za-z])")]
    private static partial Regex AbiPattern();
}
