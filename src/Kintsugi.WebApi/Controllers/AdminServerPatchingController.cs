using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Commands.ServerPatching;
using Kintsugi.Domain.Enums;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// A server's patch mode and Do now (IP-1130), from the Hosts page's Servers view.
/// </summary>
/// <remarks>
/// Browser-driven, so under <c>api/admin</c> and behind <c>[RequireAdminSession]</c> (the root CLAUDE.md's route checklist):
/// nginx's agent regex never matches it, and the general <c>/api</c> location proxies it from above the SPA fallback, so
/// nginx needs no change. Do now makes a server patch and restart, so an anonymous caller here could restart one at will.
/// The agent side has no route at all: the server's answer rides on the check-in (<c>CreateHostResult.ServerPatching</c>).
/// </remarks>
[ApiController]
[Route("api/admin/server-patching")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminServerPatchingController : ControllerBase
{
    private readonly ISender _sender;

    public AdminServerPatchingController(ISender sender)
    {
        _sender = sender;
    }

    /// <summary>The body of <see cref="SetMode"/>. <c>window</c> is read only for <c>Window</c> mode.</summary>
    public record ModeBody(ServerPatchMode Mode, ServerPatchWindowDto? Window);

    /// <summary>Sets a server's patch mode, and its weekly window for Window mode. An end-user device is a 400.</summary>
    [HttpPut("{hostId:guid}/mode")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetMode(Guid hostId, [FromBody] ModeBody body, CancellationToken cancellationToken)
    {
        await _sender.Send(
            new SetServerPatchModeCommand(hostId, body.Mode, body.Window, AdminRemoteControlController.DescribeRequester(User)),
            cancellationToken);
        return NoContent();
    }

    /// <summary>Do now: the server patches, and restarts if it needs to, at its next check-in. Window and Manual mode only;
    /// an end-user device, Anytime mode or maintenance mode is a 400.</summary>
    [HttpPost("{hostId:guid}/do-now")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DoNow(Guid hostId, CancellationToken cancellationToken)
    {
        await _sender.Send(new RequestServerPatchRunCommand(hostId, AdminRemoteControlController.DescribeRequester(User)), cancellationToken);
        return NoContent();
    }
}
