using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Wifi;

/// <summary>The Wi-Fi screen's list.</summary>
public record GetWifiNetworksQuery : IRequest<IReadOnlyList<WifiNetworkDto>>;

/// <summary>One network's row, as a save answers.</summary>
public record GetWifiNetworkQuery(Guid Id) : IRequest<WifiNetworkDto>;

/// <summary>The devices one network is served to, with what each last reported.</summary>
public record GetWifiNetworkHostsQuery(Guid NetworkId) : IRequest<IReadOnlyList<WifiNetworkHostDto>>;

/// <summary>The networks one device gets: the host page's Wi-Fi panel.</summary>
public record GetHostWifiQuery(Guid HostId) : IRequest<IReadOnlyList<HostWifiDto>>;

internal static class WifiRows
{
    public static string StateName(HostWifiState? state) => state is null ? "Waiting" : state.State.ToString();
}

public class GetWifiNetworksQueryHandler : IRequestHandler<GetWifiNetworksQuery, IReadOnlyList<WifiNetworkDto>>
{
    private readonly IWifiNetworkRepository _networks;
    private readonly IHostRepository _hosts;

    public GetWifiNetworksQueryHandler(IWifiNetworkRepository networks, IHostRepository hosts)
    {
        _networks = networks;
        _hosts = hosts;
    }

    public async Task<IReadOnlyList<WifiNetworkDto>> Handle(GetWifiNetworksQuery request, CancellationToken cancellationToken) =>
        await WifiNetworkListBuilder.BuildAsync(_networks, _hosts, null, cancellationToken);
}

public class GetWifiNetworkQueryHandler : IRequestHandler<GetWifiNetworkQuery, WifiNetworkDto>
{
    private readonly IWifiNetworkRepository _networks;
    private readonly IHostRepository _hosts;

    public GetWifiNetworkQueryHandler(IWifiNetworkRepository networks, IHostRepository hosts)
    {
        _networks = networks;
        _hosts = hosts;
    }

    public async Task<WifiNetworkDto> Handle(GetWifiNetworkQuery request, CancellationToken cancellationToken) =>
        (await WifiNetworkListBuilder.BuildAsync(_networks, _hosts, request.Id, cancellationToken)).SingleOrDefault()
        ?? throw new NotFoundException($"No Wi-Fi network with id '{request.Id}'.");
}

/// <summary>Builds the admin rows with the counts, once per device the way the agent's own fetch computes it.</summary>
internal static class WifiNetworkListBuilder
{
    public static async Task<IReadOnlyList<WifiNetworkDto>> BuildAsync(
        IWifiNetworkRepository repository, IHostRepository hostRepository, Guid? only, CancellationToken cancellationToken)
    {
        var networks = (await repository.GetAllAsync(cancellationToken)).Where(n => only is null || n.Id == only).ToList();
        var states = await repository.GetStatesAsync(cancellationToken);
        var hosts = await hostRepository.GetAllAsync(cancellationToken);
        var names = hosts.ToDictionary(h => h.Id, h => h.Hostname);
        var stateOf = states.ToDictionary(s => (s.HostId, s.WifiNetworkId));

        var tally = networks.ToDictionary(n => n.Id, _ => new int[8]);
        foreach (var host in hosts)
        {
            foreach (var network in WifiAssignment.ServedTo(host, networks))
            {
                var t = tally[network.Id];
                t[0]++;
                if (!stateOf.TryGetValue((host.Id, network.Id), out var state))
                {
                    t[5]++;
                    continue;
                }

                switch (state.State)
                {
                    case WifiInstallState.Installed:
                        // Only the current revision counts as current: a report claiming a future one is not "up to date", and is not older either.
                        if (state.Revision == network.Revision) t[1]++;
                        else if (state.Revision < network.Revision) t[2]++;
                        t[7]++;
                        break;
                    case WifiInstallState.Failed:
                        t[3]++;
                        break;
                    default:
                        t[4]++;
                        break;
                }

                if (state.LastJoinedRevision == network.Revision)
                {
                    t[6]++;
                }
            }
        }

        return networks.Select(n =>
            {
                var t = tally[n.Id];
                return new WifiNetworkDto(
                    n.Id, n.Ssid, n.Security, n.Hidden, n.Windows, n.MacOs, n.Linux, n.Everyone,
                    n.AssignedHostIds.Where(names.ContainsKey).Select(id => new WifiPilotHostDto(id, names[id]))
                        .OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                    n.Replaces, n.Revision, n.UpdatedAtUtc ?? n.CreatedAtUtc, n.UpdatedBy ?? n.CreatedBy,
                    t[0], t[1], t[2], t[3], t[4], t[5], t[6], t[7]);
            })
            .ToList();
    }
}

public class GetWifiNetworkHostsQueryHandler : IRequestHandler<GetWifiNetworkHostsQuery, IReadOnlyList<WifiNetworkHostDto>>
{
    private readonly IWifiNetworkRepository _networks;
    private readonly IHostRepository _hosts;

    public GetWifiNetworkHostsQueryHandler(IWifiNetworkRepository networks, IHostRepository hosts)
    {
        _networks = networks;
        _hosts = hosts;
    }

    public async Task<IReadOnlyList<WifiNetworkHostDto>> Handle(GetWifiNetworkHostsQuery request, CancellationToken cancellationToken)
    {
        var network = await _networks.GetAsync(request.NetworkId, cancellationToken)
            ?? throw new NotFoundException($"No Wi-Fi network with id '{request.NetworkId}'.");
        var stateOf = (await _networks.GetStatesForNetworkAsync(network.Id, cancellationToken)).ToDictionary(s => s.HostId);

        var rows = new List<WifiNetworkHostDto>();
        foreach (var host in await _hosts.GetAllAsync(cancellationToken))
        {
            if (WifiAssignment.ServedTo(host, [network]).Count == 0)
            {
                continue;
            }

            stateOf.TryGetValue(host.Id, out var state);
            rows.Add(new WifiNetworkHostDto(
                host.Id, host.Hostname, PlatformBucket.From(host.OperatingSystem), WifiRows.StateName(state), state?.Revision, state?.Detail,
                state?.ReportedUtc, state?.LastJoinedUtc, state?.LastJoinedRevision));
        }

        return rows.OrderBy(r => r.Hostname, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

public class GetHostWifiQueryHandler : IRequestHandler<GetHostWifiQuery, IReadOnlyList<HostWifiDto>>
{
    private readonly IWifiNetworkRepository _networks;
    private readonly IHostRepository _hosts;

    public GetHostWifiQueryHandler(IWifiNetworkRepository networks, IHostRepository hosts)
    {
        _networks = networks;
        _hosts = hosts;
    }

    public async Task<IReadOnlyList<HostWifiDto>> Handle(GetHostWifiQuery request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken)
            ?? throw new NotFoundException($"No host with id '{request.HostId}'.");
        var stateOf = (await _networks.GetStatesForHostAsync(host.Id, cancellationToken)).ToDictionary(s => s.WifiNetworkId);

        return WifiAssignment.ServedTo(host, await _networks.GetAllAsync(cancellationToken))
            .Select(n =>
            {
                stateOf.TryGetValue(n.Id, out var state);
                return new HostWifiDto(
                    n.Id, n.Ssid, n.Revision, WifiRows.StateName(state), state?.Revision, state?.Detail, state?.ReportedUtc,
                    state?.LastJoinedUtc, state?.LastJoinedRevision);
            })
            .ToList();
    }
}
