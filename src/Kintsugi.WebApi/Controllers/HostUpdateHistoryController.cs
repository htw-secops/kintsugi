using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.UpdateHistory;
using Kintsugi.Application.UpdateHistory.Commands.ReportUpdateHistory;
using Kintsugi.Application.UpdateHistory.Queries.GetUpdateHistory;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// A Windows host's own Windows Update history: the agent sends it, an administrator reads it.
/// </summary>
/// <remarks>
/// The agent's route is registered here and <b>added to nginx's exact-match agent regex in <c>nginx/default.conf</c></b>:
/// without that edit it is reachable with no client certificate at all. The read route is under <c>api/admin</c>, which
/// that regex can never match, and behind <c>[RequireAdminSession]</c>.
/// </remarks>
[ApiController]
[Produces("application/json")]
public class HostUpdateHistoryController : ControllerBase
{
    private readonly ISender _sender;

    public HostUpdateHistoryController(ISender sender)
    {
        _sender = sender;
    }

    [HttpPost("/api/update-history")]
    [RequireAgentIdentity]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Report(ReportUpdateHistoryCommand command, CancellationToken cancellationToken)
    {
        await _sender.Send(command, cancellationToken);
        return NoContent();
    }

    [HttpGet("/api/admin/update-history/{hostId:guid}")]
    [RequireAdminSession]
    [ProducesResponseType(typeof(UpdateHistoryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UpdateHistoryDto>> Get(Guid hostId, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetUpdateHistoryQuery(hostId), cancellationToken));
}
