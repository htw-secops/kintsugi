using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Wifi;

// Each agent's half (its wifi module): fetch this device's networks at the hourly check-in, then report what it did.
// Both carry the serial number, which [RequireAgentIdentity] compares with the certificate nginx verified.

/// <summary><c>GET /api/wifi-networks</c>: the signed networks this device gets, passphrase included.</summary>
public record GetAgentWifiNetworksQuery(string SerialNumber) : IRequest<AgentWifiNetworksDto>, IAgentScopedRequest;

/// <summary><c>POST /api/wifi-results</c>: one result per network the agent was served, sent even when there are none, so
/// rows for networks the device no longer gets are cleared.</summary>
public record ReportWifiResultsCommand(string SerialNumber, IReadOnlyList<WifiResultInput> Results) : IRequest, IAgentScopedRequest;

/// <param name="State">A <see cref="WifiInstallState"/> member name.</param>
/// <param name="Revision">The revision the result is about.</param>
/// <param name="Joined">Whether the device was associated with this SSID right now; null when it could not tell.</param>
public record WifiResultInput(Guid NetworkId, string State, int Revision, bool? Joined, string? Detail);

public class ReportWifiResultsCommandValidator : AbstractValidator<ReportWifiResultsCommand>
{
    public const int MaxResults = 50;

    /// <summary>Generous on purpose: a longer detail is cut to <see cref="HostWifiState.MaxDetailLength"/> when stored,
    /// rather than costing the whole report a 400.</summary>
    public const int MaxDetailLength = 8000;

    public ReportWifiResultsCommandValidator()
    {
        RuleFor(c => c.SerialNumber).NotEmpty().MaximumLength(255);
        RuleFor(c => c.Results).NotNull().Must(r => r is null || r.Count <= MaxResults)
            .WithMessage($"At most {MaxResults} Wi-Fi results in one report.");
        RuleForEach(c => c.Results).ChildRules(r =>
        {
            r.RuleFor(x => x.State).NotEmpty().Must(s => Enum.TryParse<WifiInstallState>(s, ignoreCase: false, out var v) && Enum.IsDefined(v))
                .WithMessage("State must be Installed, Failed or NotApplicable.");
            r.RuleFor(x => x.Revision).GreaterThanOrEqualTo(1);
            r.RuleFor(x => x.Detail).MaximumLength(MaxDetailLength);
        });
    }
}

public class GetAgentWifiNetworksQueryHandler : IRequestHandler<GetAgentWifiNetworksQuery, AgentWifiNetworksDto>
{
    private readonly IWifiNetworkRepository _networks;
    private readonly IHostRepository _hosts;

    public GetAgentWifiNetworksQueryHandler(IWifiNetworkRepository networks, IHostRepository hosts)
    {
        _networks = networks;
        _hosts = hosts;
    }

    public async Task<AgentWifiNetworksDto> Handle(GetAgentWifiNetworksQuery request, CancellationToken cancellationToken)
    {
        // Nothing rather than a 404, as for printers: an enrolled host that has not registered yet has no networks.
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);
        if (host is null)
        {
            return new AgentWifiNetworksDto([]);
        }

        var served = WifiAssignment.ServedTo(host, await _networks.GetAllAsync(cancellationToken));
        return new AgentWifiNetworksDto(
            served.Select(n => new AgentWifiNetworkDto(n.Id, n.Revision, n.Ssid, n.Security, n.Passphrase, n.Hidden, n.Replaces, n.Signature!)).ToList());
    }
}

public class ReportWifiResultsCommandHandler : IRequestHandler<ReportWifiResultsCommand>
{
    private readonly IWifiNetworkRepository _networks;
    private readonly IHostRepository _hosts;
    private readonly IUnitOfWork _unitOfWork;

    public ReportWifiResultsCommandHandler(IWifiNetworkRepository networks, IHostRepository hosts, IUnitOfWork unitOfWork)
    {
        _networks = networks;
        _hosts = hosts;
        _unitOfWork = unitOfWork;
    }

    public async Task Handle(ReportWifiResultsCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);
        if (host is null)
        {
            return;
        }

        var states = await _networks.GetStatesForHostAsync(host.Id, cancellationToken);
        var served = WifiAssignment.ServedTo(host, await _networks.GetAllAsync(cancellationToken)).Select(n => n.Id).ToHashSet();
        var now = DateTimeOffset.UtcNow;

        // Only for networks this device is served now: anything else would let an agent record a network onto itself.
        foreach (var result in request.Results.Where(r => served.Contains(r.NetworkId)).GroupBy(r => r.NetworkId).Select(g => g.Last()))
        {
            var state = Enum.Parse<WifiInstallState>(result.State);
            if (states.FirstOrDefault(s => s.WifiNetworkId == result.NetworkId) is { } row)
            {
                row.Update(state, result.Revision, result.Joined, result.Detail, now);
            }
            else
            {
                await _networks.AddStateAsync(
                    HostWifiState.Record(host.Id, result.NetworkId, state, result.Revision, result.Joined, result.Detail, now), cancellationToken);
            }
        }

        // A network this device is no longer served has been removed by the agent, so its row goes.
        _networks.RemoveStates(states.Where(s => !served.Contains(s.WifiNetworkId)));
        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }
}
