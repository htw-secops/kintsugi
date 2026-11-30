using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.UpdateDownloads.Commands.ReportUpdateDownloads;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The Windows agent's report of where each pending update stands in its download ahead of the install.
/// </summary>
/// <remarks>
/// Route registered here and <b>added to nginx's exact-match agent regex in <c>nginx/default.conf</c></b>:
/// without that edit the route is reachable with no client certificate at all, and nothing in this file
/// would say so. <c>[RequireAgentIdentity]</c> then ties the report to the host the certificate belongs to.
/// </remarks>
[ApiController]
[Produces("application/json")]
public class HostUpdateDownloadsController : ControllerBase
{
    private readonly ISender _sender;

    public HostUpdateDownloadsController(ISender sender)
    {
        _sender = sender;
    }

    [HttpPost("/api/update-downloads")]
    [RequireAgentIdentity]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Report(ReportUpdateDownloadsCommand command, CancellationToken cancellationToken)
    {
        await _sender.Send(command, cancellationToken);
        return NoContent();
    }
}
