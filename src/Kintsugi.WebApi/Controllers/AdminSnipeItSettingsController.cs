using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SnipeIt;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// Settings > Snipe-IT (IP-1136): the one Snipe-IT connection, the PC asset sync's field map and pickers, "Sync now" and
/// "Allow this run once", and the last run's report; the monitor settings and office networks, with their bulk paste
/// (IP-1137).
/// </summary>
/// <remarks>
/// <c>[RequireAdminSession]</c> on the class: nothing here is an agent or integration route, the PUT stores the Snipe
/// token, and <c>options</c> spends it. The path is under <c>/api/admin/</c>, so nginx serves it from its general
/// <c>/api</c> location and it can never match the agent-certificate regex (<c>SnipeItSettingsRouteTests</c>).
/// </remarks>
[ApiController]
[Route("api/admin/snipe-it-settings")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminSnipeItSettingsController : ControllerBase
{
    private readonly ISender _sender;
    private readonly ISnipeItSyncCoordinator _coordinator;

    public AdminSnipeItSettingsController(ISender sender, ISnipeItSyncCoordinator coordinator)
    {
        _sender = sender;
        _coordinator = coordinator;
    }

    [HttpGet]
    [ProducesResponseType(typeof(SnipeItSettingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<SnipeItSettingsDto>> Get(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetSnipeItSettingsQuery(), cancellationToken));

    [HttpPut]
    [ProducesResponseType(typeof(SnipeItSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SnipeItSettingsDto>> Update(UpdateSnipeItSettingsCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));

    /// <summary>Snipe's custom fields, status labels, categories and fieldsets, read live through the stored connection
    /// for the page's pickers. 409 until a connection is saved; a Snipe failure is a 502 with its status code.</summary>
    [HttpGet("options")]
    [ProducesResponseType(typeof(SnipeItOptionsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SnipeItOptionsDto>> Options(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetSnipeItOptionsQuery(), cancellationToken));

    /// <summary>Reads a bulk paste of <c>network = location id</c> lines into office networks, with each refused line and
    /// its reason. Stores nothing (IP-1137).</summary>
    [HttpPost("office-networks/parse")]
    [ProducesResponseType(typeof(Kintsugi.Domain.Entities.SnipeItOfficeNetworkPaste), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<Kintsugi.Domain.Entities.SnipeItOfficeNetworkPaste>> ParseOfficeNetworks(
        ParseSnipeItOfficeNetworksCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));

    /// <summary>Arms the change breaker's one-shot override for the next real run.</summary>
    [HttpPost("allow-next-run")]
    [ProducesResponseType(typeof(SnipeItSettingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<SnipeItSettingsDto>> AllowNextRun(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new AllowNextSnipeItRunCommand(), cancellationToken));

    /// <summary>Asks the background service to run now. 202, then poll <c>sync-status</c>; 409 when a run is already in
    /// flight, as Vanta's Sync now answers.</summary>
    [HttpPost("sync")]
    [ProducesResponseType(typeof(SnipeItSyncStatusDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<SnipeItSyncStatusDto> Sync()
    {
        if (!_coordinator.TryRequestStart())
        {
            return Conflict(new ProblemDetails
            {
                Title = "A Snipe-IT sync is already running.",
                Detail = "Wait for the run in progress to finish before starting another.",
                Status = StatusCodes.Status409Conflict,
            });
        }

        return Accepted(_coordinator.GetStatus());
    }

    [HttpGet("sync-status")]
    [ProducesResponseType(typeof(SnipeItSyncStatusDto), StatusCodes.Status200OK)]
    public ActionResult<SnipeItSyncStatusDto> SyncStatus() => Ok(_coordinator.GetStatus());
}
