using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Authentication;
using Kintsugi.Application.Location;
using Kintsugi.Application.Location.Commands.SetHostLocationOverride;
using Kintsugi.Application.Location.Queries;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// Where the fleet's devices are (IP-1218): the latest pin per host, one host's history, and its location override. Under
/// <c>api/admin</c>, so nginx's agent regex can never match it, and behind <c>[RequireAdminSession]</c>.
/// </summary>
/// <remarks>
/// Every read of a position writes one log line saying who looked, and every change to a host's override writes one saying who
/// switched collection on or off (the fleet setting's write logs in <c>AdminSettingsController</c>). shortcut: these are
/// <c>ILogger</c> lines, not audit events, because no audit emitter ships events yet (src/CLAUDE.md, "Nothing ships events
/// yet"). Move them to the audit pipeline once it does. The administrator's email is logged as it is, deliberately: it is the
/// audit line.
/// </remarks>
[ApiController]
[Route("api/admin")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminLocationsController : ControllerBase
{
    private readonly ISender _sender;
    private readonly ILogger<AdminLocationsController> _logger;

    public AdminLocationsController(ISender sender, ILogger<AdminLocationsController> logger)
    {
        _sender = sender;
        _logger = logger;
    }

    [HttpGet("locations/latest")]
    [ProducesResponseType(typeof(IReadOnlyList<LatestHostLocationDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<LatestHostLocationDto>>> Latest(CancellationToken cancellationToken)
    {
        LogLook("locations/latest", null);
        return Ok(await _sender.Send(new GetLatestLocationsQuery(), cancellationToken));
    }

    [HttpGet("hosts/{id:guid}/locations")]
    [ProducesResponseType(typeof(IReadOnlyList<HostLocationDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<HostLocationDto>>> ForHost(
        Guid id, [FromQuery] DateTimeOffset fromUtc, [FromQuery] DateTimeOffset toUtc, CancellationToken cancellationToken)
    {
        LogLook("hosts/{id}/locations", id);
        return Ok(await _sender.Send(new GetHostLocationsQuery(id, fromUtc.ToUniversalTime(), toUtc.ToUniversalTime()), cancellationToken));
    }

    /// <summary>The host panel's location section: override, effective setting, status and last reading.</summary>
    [HttpGet("hosts/{id:guid}/location")]
    [ProducesResponseType(typeof(HostLocationSummaryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HostLocationSummaryDto>> Summary(Guid id, CancellationToken cancellationToken)
    {
        LogLook("hosts/{id}/location", id);
        return Ok(await _sender.Send(new GetHostLocationSummaryQuery(id), cancellationToken));
    }

    /// <summary>Null for either field means "use the fleet setting".</summary>
    [HttpPut("hosts/{id:guid}/location-override")]
    [ProducesResponseType(typeof(HostLocationSummaryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HostLocationSummaryDto>> SetOverride(
        Guid id, LocationOverrideRequest body, CancellationToken cancellationToken)
    {
        var summary = await _sender.Send(new SetHostLocationOverrideCommand(id, body.Enabled, body.IntervalMinutes), cancellationToken);

        // After the command succeeded, so a refused value is not logged as a change. Null is "use the fleet setting".
        _logger.LogInformation(
            "Location override set by {AdminEmail}: host {HostId} enabled {Enabled} intervalMinutes {IntervalMinutes} (null = fleet setting)",
            AdminIdentity.VerifiedEmailOf(User) ?? "(authentication off)", id,
            body.Enabled?.ToString() ?? "fleet setting", body.IntervalMinutes?.ToString() ?? "fleet setting");
        return Ok(summary);
    }

    private void LogLook(string endpoint, Guid? hostId) =>
        _logger.LogInformation(
            "Location read by {AdminEmail}: {Endpoint} host {HostId}",
            AdminIdentity.VerifiedEmailOf(User) ?? "(authentication off)", endpoint, hostId?.ToString() ?? "all");
}

public record LocationOverrideRequest(bool? Enabled, int? IntervalMinutes);
