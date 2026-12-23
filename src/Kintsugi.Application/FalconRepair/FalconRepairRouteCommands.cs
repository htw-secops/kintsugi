using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.DeviceReport;
using Kintsugi.Application.HostActivity;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Application.FalconRepair;

/// <param name="CanClose">An administrator can close it by hand: it failed, its clean-up is done, and CrowdStrike is not verified back.</param>
public record FalconRepairRouteDto(
    Guid Id, string State, string? LastError, DateTimeOffset RequestedAtUtc, DateTimeOffset StateChangedAtUtc, bool Open, string RequestedBy,
    bool CanClose = false, string? ClosedBy = null, DateTimeOffset? ClosedAtUtc = null);

/// <param name="Blocked">A Windows failure on this host names a CrowdStrike driver and 0xC1900101: the host shows "Repair blocked by CrowdStrike".</param>
/// <param name="CanStart">The button is offered: blocked, no route open for the host, and room fleet-wide.</param>
/// <param name="WhyNot">In words, when <paramref name="CanStart"/> is false and the host is blocked.</param>
public record FalconRepairRouteStatusDto(bool Blocked, bool CanStart, string? WhyNot, FalconRepairRouteDto? Route);

public record GetFalconRepairRouteQuery(Guid HostId) : IRequest<FalconRepairRouteStatusDto>;

/// <summary>An administrator closes a failed route that can never finish: its clean-up is done, but CrowdStrike will not come back (the PC is retired or gone). It
/// records who and when. **CrowdStrike may still be missing from that PC**; closing only stops Kintsugi waiting for it.</summary>
public record CloseFalconRepairRouteCommand(Guid HostId, string Actor) : IRequest<FalconRepairRouteDto>;

/// <summary>An administrator stops the route on this PC. It fails the route, and the ordinary clean-up does the rest: the temporary Falcon objects
/// are deleted, an uninstall request no PC has taken is withdrawn, and CrowdStrike is put back if it had been removed.</summary>
public record CancelFalconRepairRouteCommand(Guid HostId, string Actor) : IRequest<FalconRepairRouteDto>;

/// <summary>An administrator's click. The only thing that starts a route: there is no setting and no background trigger.</summary>
public record RequestFalconRepairRouteCommand(Guid HostId, string RequestedBy) : IRequest<FalconRepairRouteDto>;

/// <summary>What the Falcon settings screen shows about the two scopes a route needs, and the last time one was missing.</summary>
public record FalconRepairScopesDto(IReadOnlyList<string> Required, string? LastScopeProblem);

public record GetFalconRepairScopesQuery : IRequest<FalconRepairScopesDto>;

public static class FalconRepairRouteMapping
{
    public static FalconRepairRouteDto ToDto(FalconRepairRoute r) =>
        new(r.Id, r.State.ToString(), r.LastError, r.RequestedAtUtc, r.StateChangedAtUtc, r.IsOpen, r.RequestedBy, r.CanBeClosedByAdmin, r.ClosedBy, r.ClosedAtUtc);

    public static readonly IReadOnlyList<string> Scopes = ["Host groups: Write", "Sensor update policies: Write"];
}

public class FalconRepairRouteQueryHandlers :
    IRequestHandler<GetFalconRepairRouteQuery, FalconRepairRouteStatusDto>,
    IRequestHandler<GetFalconRepairScopesQuery, FalconRepairScopesDto>
{
    private readonly IHostRepository _hosts;
    private readonly IPatchFailureRepository _failures;
    private readonly IFalconRepairRouteRepository _routes;

    public FalconRepairRouteQueryHandlers(IHostRepository hosts, IPatchFailureRepository failures, IFalconRepairRouteRepository routes)
    {
        _hosts = hosts;
        _failures = failures;
        _routes = routes;
    }

    public async Task<FalconRepairRouteStatusDto> Handle(GetFalconRepairRouteQuery request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken) ?? throw new NotFoundException($"No device with id '{request.HostId}'.");
        var latest = await _routes.GetLatestForHostAsync(host.Id, cancellationToken);
        var blocked = DevicePlatform.Of(host.OperatingSystem) == "Windows"
            && FalconRepairTrigger.Matches(await _failures.GetOutstandingForHostAsync(host.Id, cancellationToken));
        var open = (await _routes.GetOpenAsync(cancellationToken));
        string? why = null;
        if (latest is { IsOpen: true })
        {
            why = "A repair route is already running for this PC.";
        }
        else if (open.Count >= FalconRepairRoute.MaxOpenFleetWide)
        {
            why = $"{FalconRepairRoute.MaxOpenFleetWide} repair routes are already running across the fleet. Wait for one to finish.";
        }
        else if (host.Role == HostRole.Server)
        {
            why = "Kintsugi does not remove CrowdStrike from a server.";
        }

        return new FalconRepairRouteStatusDto(blocked || latest is { IsOpen: true }, blocked && why is null, blocked ? why : null, latest is null ? null : FalconRepairRouteMapping.ToDto(latest));
    }

    public async Task<FalconRepairScopesDto> Handle(GetFalconRepairScopesQuery request, CancellationToken cancellationToken)
    {
        var failed = await _routes.GetLatestScopeFailureAsync(cancellationToken);
        return new FalconRepairScopesDto(FalconRepairRouteMapping.Scopes, failed?.LastError);
    }
}

public class RequestFalconRepairRouteCommandHandler : IRequestHandler<RequestFalconRepairRouteCommand, FalconRepairRouteDto>
{
    private readonly IHostRepository _hosts;
    private readonly IPatchFailureRepository _failures;
    private readonly ISecurityAgentRepository _agents;
    private readonly IFalconSettingsRepository _falcon;
    private readonly IFalconRepairRouteRepository _routes;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public RequestFalconRepairRouteCommandHandler(
        IHostRepository hosts, IPatchFailureRepository failures, ISecurityAgentRepository agents, IFalconSettingsRepository falcon,
        IFalconRepairRouteRepository routes, IHostEventRecorder events, IUnitOfWork unitOfWork, TimeProvider time)
    {
        _hosts = hosts;
        _failures = failures;
        _agents = agents;
        _falcon = falcon;
        _routes = routes;
        _events = events;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task<FalconRepairRouteDto> Handle(RequestFalconRepairRouteCommand request, CancellationToken cancellationToken)
    {
        // Under the same lock as the background pass, so two clicks, or a click and a pass on another replica, never both see "no open route".
        await using var gate = await _routes.LockAsync(wait: true, cancellationToken)
            ?? throw new ConflictException("Another change to the CrowdStrike repair routes is in progress. Try again in a moment.");
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken) ?? throw new NotFoundException($"No device with id '{request.HostId}'.");
        if (DevicePlatform.Of(host.OperatingSystem) != "Windows" || host.Role == HostRole.Server)
        {
            throw new DomainException("Only a Windows PC can have CrowdStrike removed for a repair install.");
        }

        if (!FalconRepairTrigger.Matches(await _failures.GetOutstandingForHostAsync(host.Id, cancellationToken)))
        {
            throw new DomainException("This PC's repair has not been blocked by a CrowdStrike driver, so there is nothing to remove it for.");
        }

        var open = await _routes.GetOpenAsync(cancellationToken);
        if (open.Any(r => r.HostId == host.Id))
        {
            throw new ConflictException("A repair route is already running for this PC.");
        }

        if (open.Count >= FalconRepairRoute.MaxOpenFleetWide)
        {
            throw new ConflictException($"{FalconRepairRoute.MaxOpenFleetWide} repair routes are already running across the fleet. Wait for one to finish.");
        }

        if (await _falcon.GetAsync(cancellationToken) is not { IsConfigured: true })
        {
            throw new DomainException("Falcon is not set up: save the API client ID and secret on the Falcon settings screen first.");
        }

        var row = (await _agents.GetForHostAsync(host.Id, cancellationToken))
            .FirstOrDefault(r => string.Equals(r.Provider, FalconTagging.FalconTag.Provider, StringComparison.OrdinalIgnoreCase));
        if (row is not { Status: SecurityAgentStatus.Ok, DeviceId: { Length: > 0 } deviceId } || string.IsNullOrWhiteSpace(row.Version))
        {
            throw new DomainException("This PC's Falcon is not reporting ok with a device id and version, so Kintsugi cannot tell which sensor to put back.");
        }

        var now = _time.GetUtcNow();
        var route = FalconRepairRoute.Request(host.Id, request.RequestedBy, deviceId, row.Version, now);
        await _routes.AddAsync(route, cancellationToken);
        await _events.FalconRepairRouteAsync(host.Id, request.RequestedBy, "Requested: CrowdStrike will be removed for the repair install and put back afterwards.", now, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return FalconRepairRouteMapping.ToDto(route);
    }
}

public class CancelFalconRepairRouteCommandHandler : IRequestHandler<CancelFalconRepairRouteCommand, FalconRepairRouteDto>
{
    private readonly IFalconRepairRouteRepository _routes;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public CancelFalconRepairRouteCommandHandler(IFalconRepairRouteRepository routes, IHostEventRecorder events, IUnitOfWork unitOfWork, TimeProvider time)
    {
        _routes = routes;
        _events = events;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task<FalconRepairRouteDto> Handle(CancelFalconRepairRouteCommand request, CancellationToken cancellationToken)
    {
        await using var gate = await _routes.LockAsync(wait: true, cancellationToken)
            ?? throw new ConflictException("Another change to the CrowdStrike repair routes is in progress. Try again in a moment.");
        var route = (await _routes.GetOpenAsync(cancellationToken)).FirstOrDefault(r => r.HostId == request.HostId)
            ?? throw new NotFoundException("No CrowdStrike repair route is open for this PC.");
        if (route.State == FalconRepairRouteState.Failed)
        {
            throw new ConflictException("This route has already stopped and is finishing: it is cleaning up and putting CrowdStrike back if it was removed.");
        }

        var now = _time.GetUtcNow();
        var putBack = route.UninstalledUtc is not null ? " CrowdStrike is being put back." : string.Empty;
        route.Fail($"Cancelled by {request.Actor}.", now);
        await _events.FalconRepairRouteAsync(route.HostId, request.Actor, $"Cancelled: the route stops and cleans up.{putBack}", now, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return FalconRepairRouteMapping.ToDto(route);
    }
}

public class CloseFalconRepairRouteCommandHandler : IRequestHandler<CloseFalconRepairRouteCommand, FalconRepairRouteDto>
{
    private readonly IFalconRepairRouteRepository _routes;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public CloseFalconRepairRouteCommandHandler(IFalconRepairRouteRepository routes, IHostEventRecorder events, IUnitOfWork unitOfWork, TimeProvider time)
    {
        _routes = routes;
        _events = events;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task<FalconRepairRouteDto> Handle(CloseFalconRepairRouteCommand request, CancellationToken cancellationToken)
    {
        await using var gate = await _routes.LockAsync(wait: true, cancellationToken)
            ?? throw new ConflictException("Another change to the CrowdStrike repair routes is in progress. Try again in a moment.");
        var route = (await _routes.GetOpenAsync(cancellationToken)).FirstOrDefault(r => r.HostId == request.HostId)
            ?? throw new NotFoundException("No CrowdStrike repair route is open for this PC.");
        if (!route.CanBeClosedByAdmin)
        {
            throw new ConflictException("This route is not ready to close by hand: it can be closed once it has failed and finished cleaning up in Falcon.");
        }

        var now = _time.GetUtcNow();
        route.CloseByAdmin(request.Actor, now);
        await _events.FalconRepairRouteAsync(route.HostId, request.Actor, "Closed by hand while CrowdStrike was not verified back: this PC may still be without CrowdStrike.", now, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return FalconRepairRouteMapping.ToDto(route);
    }
}
