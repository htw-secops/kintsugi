using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Authentication;
using Kintsugi.Application.Wifi;
using Kintsugi.Domain.Enums;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The Wi-Fi screen: the networks Kintsugi keeps on devices, who gets each, and how far each has got. The agents' end is
/// <see cref="WifiNetworksController"/>.
/// </summary>
/// <remarks>
/// <c>[RequireAdminSession]</c> on the class and under <c>/api/admin/</c>, so nginx's general <c>/api</c> location covers it.
/// Saving is what signs a network, which is why only a signed-in administrator can; who saved is taken from the session,
/// never the body. <strong>No response here carries the passphrase</strong>: it is write-only.
/// </remarks>
[ApiController]
[Route("api/admin")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminWifiNetworksController : ControllerBase
{
    private readonly ISender _sender;

    public AdminWifiNetworksController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet("wifi-networks")]
    [ProducesResponseType(typeof(IReadOnlyList<WifiNetworkDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<WifiNetworkDto>>> Get(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetWifiNetworksQuery(), cancellationToken));

    [HttpPost("wifi-networks")]
    [ProducesResponseType(typeof(WifiNetworkDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<WifiNetworkDto>> Create(SaveWifiNetworkRequest request, CancellationToken cancellationToken)
    {
        var saved = await _sender.Send(request.ToCommand(null, AdminIdentity.SignerOf(User)), cancellationToken);
        return Created($"/api/admin/wifi-networks/{saved.Id}", saved);
    }

    [HttpPut("wifi-networks/{id:guid}")]
    [ProducesResponseType(typeof(WifiNetworkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<WifiNetworkDto>> Update(Guid id, SaveWifiNetworkRequest request, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(request.ToCommand(id, AdminIdentity.SignerOf(User)), cancellationToken));

    [HttpDelete("wifi-networks/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        await _sender.Send(new DeleteWifiNetworkCommand(id), cancellationToken);
        return NoContent();
    }

    /// <summary>The devices one network is served to, with what each last reported.</summary>
    [HttpGet("wifi-networks/{id:guid}/hosts")]
    [ProducesResponseType(typeof(IReadOnlyList<WifiNetworkHostDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<WifiNetworkHostDto>>> Hosts(Guid id, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetWifiNetworkHostsQuery(id), cancellationToken));

    /// <summary>The networks one device gets: the host page's Wi-Fi panel.</summary>
    [HttpGet("wifi-networks/hosts/{hostId:guid}")]
    [ProducesResponseType(typeof(IReadOnlyList<HostWifiDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<HostWifiDto>>> ForHost(Guid hostId, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetHostWifiQuery(hostId), cancellationToken));
}

/// <summary>The save body. The passphrase is optional on an update (blank keeps it) and ToString hides it.</summary>
public sealed record SaveWifiNetworkRequest(
    string? Ssid,
    WifiSecurity Security,
    string? Passphrase,
    bool Hidden,
    bool Windows,
    bool MacOs,
    bool Linux,
    bool Everyone,
    IReadOnlyList<string>? HostNames,
    IReadOnlyList<string>? Replaces)
{
    public SaveWifiNetworkCommand ToCommand(Guid? id, string? savedBy) => new(
        id, Ssid ?? "", Security, Passphrase, Hidden, Windows, MacOs, Linux, Everyone, HostNames ?? [], Replaces ?? [], savedBy);

    public override string ToString() => "SaveWifiNetworkRequest";
}
