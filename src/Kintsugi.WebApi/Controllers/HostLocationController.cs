using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Location;
using Kintsugi.Application.Location.Commands.RecordHostLocation;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// An agent's device-location report (IP-1218). Its own single-segment path because of nginx: <c>host-location</c> is in the
/// exact-match agent regex in <c>nginx/default.conf</c>, and without that edit the route is reachable with no client certificate
/// at all. Treat the two edits as one. The answer carries the host's effective setting so a change reaches a collecting agent
/// within one interval; a host that is not collecting learns it from the check-in answer instead.
/// </summary>
[ApiController]
[Produces("application/json")]
public class HostLocationController : ControllerBase
{
    private readonly ISender _sender;

    public HostLocationController(ISender sender)
    {
        _sender = sender;
    }

    [HttpPost("/api/host-location")]
    [RequireAgentIdentity]
    [ProducesResponseType(typeof(RecordHostLocationResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RecordHostLocationResult>> Report(RecordHostLocationCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));
}
