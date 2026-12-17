using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Wifi;

/// <summary>
/// Which Wi-Fi networks a device gets: the one rule the agent's fetch, the admin screen's counts, the per-network host list
/// and the host panel all read, so they cannot disagree. See "Wi-Fi networks" in <c>src/CLAUDE.md</c>.
/// </summary>
/// <remarks>Unlike printers there is no "kept" rule: taking a device off the pilot list, with Everyone off, removes the
/// network from it at its next check-in.</remarks>
public static class WifiAssignment
{
    /// <summary>A Windows, macOS or Linux device that has not been removed. Windows Server is left out, as it is for
    /// printers: nobody joins Wi-Fi from a server.</summary>
    public static bool IsEligible(Host host) =>
        host.DeletedAtUtc is null
        && PlatformBucket.From(host.OperatingSystem) is PlatformBucket.Windows or PlatformBucket.MacOs or PlatformBucket.Linux
        && host.OperatingSystem?.Contains("Server", StringComparison.OrdinalIgnoreCase) != true;

    /// <summary>The networks <paramref name="host"/> gets, by SSID. A network without a signature is never served: the agent
    /// would refuse it anyway.</summary>
    public static IReadOnlyList<WifiNetwork> ServedTo(Host host, IEnumerable<WifiNetwork> networks)
    {
        if (!IsEligible(host))
        {
            return [];
        }

        var bucket = PlatformBucket.From(host.OperatingSystem);
        return networks
            .Where(n => n.Signature is not null
                && (bucket == PlatformBucket.Windows ? n.Windows : bucket == PlatformBucket.MacOs ? n.MacOs : n.Linux)
                && (n.Everyone || n.AssignedHostIds.Contains(host.Id)))
            .OrderBy(n => n.Ssid, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
