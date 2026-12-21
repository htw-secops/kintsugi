using Kintsugi.Application.FalconTagging;
using Kintsugi.Application.SnipeIt.Commands.SyncSnipeItAssets;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Coverage;

/// <summary>
/// Which CrowdStrike device is which Kintsugi host (IP-1320), both ways, pure. Built once per list with
/// <see cref="Build"/>. Servers count: a host here is every host not removed. See "Coverage: CrowdStrike and Snipe-IT
/// against Kintsugi" in src/CLAUDE.md.
/// </summary>
/// <remarks>
/// Order, for a device to a host: the device's id in any host's AID history (current or old), then the serial (both usable
/// by <see cref="SnipeItSync.IsUsableSerial"/>), then the hostname before its first dot, only when exactly one host has
/// that name. For a host to its device: the current AID, any AID in its history, the serial, the hostname by the same
/// rule. When several devices qualify at a step, the latest <see cref="FalconDevice.LastSeenUtc"/> wins.
/// </remarks>
public sealed class FalconMatch
{
    private readonly IReadOnlyList<Host> _hosts;
    private readonly Dictionary<string, List<Host>> _hostsByAid = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _currentAid = new();
    private readonly Dictionary<Guid, HashSet<string>> _aidHistory = new();
    private readonly Dictionary<string, List<Host>> _hostsBySerial = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Host>> _hostsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FalconDevice> _devicesByAid = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<FalconDevice>> _devicesBySerial = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<FalconDevice>> _devicesByName = new(StringComparer.OrdinalIgnoreCase);

    private FalconMatch(IReadOnlyList<Host> hosts) => _hosts = hosts;

    /// <param name="currentAids">Each host's current Falcon AID: <c>host_security_agents</c>, provider <c>crowdstrike_falcon</c>.</param>
    /// <param name="aidHistory">Every AID a host has reported: <c>host_security_agent_device_ids</c>. Other providers are ignored.</param>
    public static FalconMatch Build(
        IReadOnlyList<Host> hosts, IEnumerable<HostSecurityAgent> currentAids, IEnumerable<HostSecurityAgentDeviceId> aidHistory,
        IReadOnlyList<FalconDevice> devices)
    {
        var match = new FalconMatch(hosts);
        var byId = hosts.ToDictionary(h => h.Id);
        foreach (var agent in currentAids.Where(a => a.Provider == FalconTag.Provider && !string.IsNullOrWhiteSpace(a.DeviceId)))
        {
            match._currentAid[agent.HostId] = agent.DeviceId!;
            match.AddAid(agent.HostId, agent.DeviceId!, byId);
        }

        foreach (var row in aidHistory.Where(a => a.Provider == FalconTag.Provider))
        {
            match.AddAid(row.HostId, row.DeviceId, byId);
        }

        foreach (var host in hosts)
        {
            if (UsableKey(host.SerialNumber) is { } serial)
            {
                Add(match._hostsBySerial, serial, host);
            }

            Add(match._hostsByName, ShortName(host.Hostname), host);
        }

        foreach (var device in devices)
        {
            match._devicesByAid[device.DeviceId] = device;
            if (device.Serial is not null && UsableKey(device.Serial) is { } serial)
            {
                Add(match._devicesBySerial, serial, device);
            }

            if (ShortName(device.Hostname) is { Length: > 0 } name)
            {
                Add(match._devicesByName, name, device);
            }
        }

        return match;
    }

    /// <summary>The host this device is, or null when no host is.</summary>
    public Host? HostFor(FalconDevice device)
    {
        if (_hostsByAid.TryGetValue(device.DeviceId, out var byAid))
        {
            return Newest(byAid);
        }

        if (device.Serial is not null && UsableKey(device.Serial) is { } serial && _hostsBySerial.TryGetValue(serial, out var bySerial))
        {
            return Newest(bySerial);
        }

        return UniqueHostNamed(device.Hostname);
    }

    /// <summary>The device CrowdStrike holds for this host, or null when it holds none.</summary>
    public FalconDevice? DeviceFor(Host host)
    {
        if (_currentAid.TryGetValue(host.Id, out var current) && _devicesByAid.TryGetValue(current, out var device))
        {
            return device;
        }

        if (_aidHistory.TryGetValue(host.Id, out var history)
            && LatestSeen(history.Select(id => _devicesByAid.GetValueOrDefault(id)).OfType<FalconDevice>()) is { } old)
        {
            return old;
        }

        if (UsableKey(host.SerialNumber) is { } serial && _devicesBySerial.TryGetValue(serial, out var bySerial))
        {
            return LatestSeen(bySerial);
        }

        // Only a name no other host shares says anything: two PCs called alike would each claim the other's device.
        return UniqueHostNamed(host.Hostname) == host && _devicesByName.TryGetValue(ShortName(host.Hostname), out var byName)
            ? LatestSeen(byName) : null;
    }

    private Host? UniqueHostNamed(string? hostname) =>
        ShortName(hostname) is { Length: > 0 } name && _hostsByName.TryGetValue(name, out var named) && named.Count == 1 ? named[0] : null;

    private void AddAid(Guid hostId, string aid, Dictionary<Guid, Host> byId)
    {
        if (!byId.TryGetValue(hostId, out var host))
        {
            return;
        }

        var list = _hostsByAid.TryGetValue(aid, out var existing) ? existing : _hostsByAid[aid] = [];
        if (!list.Contains(host))
        {
            list.Add(host);
        }

        (_aidHistory.TryGetValue(hostId, out var set) ? set : _aidHistory[hostId] = new HashSet<string>(StringComparer.Ordinal)).Add(aid);
    }

    private static Host Newest(List<Host> hosts) => hosts.OrderByDescending(h => h.LastSeenUtc ?? DateTimeOffset.MinValue).First();

    private static FalconDevice? LatestSeen(IEnumerable<FalconDevice> devices) =>
        devices.OrderByDescending(d => d.LastSeenUtc ?? DateTimeOffset.MinValue).ThenBy(d => d.DeviceId, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>The comparison key for a serial, or null when it is a placeholder: those match the wrong device.</summary>
    internal static string? UsableKey(string? serial) =>
        serial is not null && SnipeItSync.IsUsableSerial(serial) ? SnipeItSync.Key(serial) : null;

    /// <summary>The hostname before its first dot, so <c>pc-01</c> and <c>PC-01.corp.example.com</c> are one name.</summary>
    internal static string ShortName(string? hostname)
    {
        var name = (hostname ?? string.Empty).Trim();
        var dot = name.IndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    private static void Add<T>(Dictionary<string, List<T>> map, string key, T value)
    {
        if (key.Length == 0)
        {
            return;
        }

        (map.TryGetValue(key, out var list) ? list : map[key] = []).Add(value);
    }
}
