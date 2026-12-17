using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Wifi;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// Each agent's two Wi-Fi routes: fetch the signed networks this device gets, and report what it did with each. The browser's
/// end is <see cref="AdminWifiNetworksController"/>.
/// </summary>
/// <remarks>
/// <strong>Both paths are in nginx's exact-match agent regex in <c>nginx/default.conf</c></strong>, each its own single
/// segment because that regex matches one, and <c>[RequireAgentIdentity]</c> ties each request to the host its certificate
/// belongs to. <c>WifiAgentRouteTests</c> fails if either drops out of the regex or loses the attribute. The GET response
/// carries the passphrase, so nothing may log response bodies on this route.
/// </remarks>
[ApiController]
[Produces("application/json")]
public class WifiNetworksController : ControllerBase
{
    private readonly ISender _sender;

    public WifiNetworksController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet("/api/wifi-networks")]
    [RequireAgentIdentity]
    [ProducesResponseType(typeof(AgentWifiNetworksDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AgentWifiNetworksDto>> Get([FromQuery] string serialNumber, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetAgentWifiNetworksQuery(serialNumber), cancellationToken));

    [HttpPost("/api/wifi-results")]
    [RequireAgentIdentity]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Report(ReportWifiResultsCommand command, CancellationToken cancellationToken)
    {
        await _sender.Send(command, cancellationToken);
        return NoContent();
    }
}
