using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Hosts;

/// <summary>
/// Which hosts the fleet's figures count: **end-user devices only** (IP-1129). A server is patched on its own
/// terms (IP-1127: hands off by default, then a per-server mode), so counting it among "devices with updates
/// waiting" or "% of the fleet compliant" would blame the end-user patch cycle for something it deliberately
/// does not do, and a handful of servers would move a fleet percentage by more than any laptop does.
/// </summary>
/// <remarks>
/// Applied where a figure is worked out, not in <c>IHostRepository</c>: the Hosts list, Vanta, the asset register
/// and every per-host check still see servers. Used by <c>AutonomyInputs</c> (the Autonomy page, its daily
/// <c>KpiSnapshot</c> rows, the devices behind a cause and Patch now by cause) and by the Horizon compliance feed.
/// Patch Health and the Hosts page's tiles are worked out in the browser and filter the same way there
/// (<c>web/lib/presentation/patch_health/patch_health_model.dart</c>, <c>hosts_bloc.dart</c>). A host whose agent has
/// not reported a role is stored as an end-user device (<see cref="Host.RecordRole"/>), so it stays counted.
/// </remarks>
public static class FleetFigures
{
    /// <summary><paramref name="hosts"/> without the servers, in the same order.</summary>
    public static IReadOnlyList<Host> EndUserDevices(IEnumerable<Host> hosts) =>
        hosts.Where(h => h.Role == HostRole.EndUserDevice).ToList();
}
