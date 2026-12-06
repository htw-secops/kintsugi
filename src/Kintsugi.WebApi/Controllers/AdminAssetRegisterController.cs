using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.AssetRegister;
using Kintsugi.Application.AssetRegister.Commands.PullAssetRegister;
using Kintsugi.Application.AssetRegister.Commands.UpdateAssetRegisterSettings;
using Kintsugi.Application.AssetRegister.Queries.GetAssetRegisterSettings;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The asset register settings (IP-1011): where the register is pulled from, who may read host health, and how the
/// last pull went.
/// </summary>
/// <remarks><c>[RequireAdminSession]</c> on the class: the URL decides where this server sends an ID token for its own
/// identity, and the caller list decides who may read every host's health. Under <c>/api/admin/</c>, so nginx serves it
/// through the general <c>/api</c> location, never the agent-certificate regex.</remarks>
[ApiController]
[Route("api/admin/asset-register")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminAssetRegisterController : ControllerBase
{
    private readonly ISender _sender;

    public AdminAssetRegisterController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet]
    [ProducesResponseType(typeof(AssetRegisterSettingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<AssetRegisterSettingsDto>> Get(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetAssetRegisterSettingsQuery(), cancellationToken));

    [HttpPut]
    [ProducesResponseType(typeof(AssetRegisterSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AssetRegisterSettingsDto>> Update(UpdateAssetRegisterSettingsCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));

    /// <summary>Pulls now rather than at the next hour. Null when the pull is not configured and enabled.</summary>
    [HttpPost("pull")]
    [ProducesResponseType(typeof(AssetRegisterPullResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<AssetRegisterPullResult?>> Pull(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new PullAssetRegisterCommand(), cancellationToken));
}
