using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.RestartPolicy.Commands.ReportRestart;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// A Windows agent's report of a finished restart cycle. Its own single-segment path because of nginx: <c>restart-reports</c>
/// is in the exact-match agent regex in <c>nginx/default.conf</c>, and without that edit the route is reachable with no
/// client certificate at all. Treat the two edits as one.
/// </summary>
[ApiController]
[Produces("application/json")]
public class RestartReportsController : ControllerBase
{
    private readonly ISender _sender;

    public RestartReportsController(ISender sender)
    {
        _sender = sender;
    }

    [HttpPost("/api/restart-reports")]
    [RequireAgentIdentity]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Report(ReportRestartCommand command, CancellationToken cancellationToken)
    {
        await _sender.Send(command, cancellationToken);
        return NoContent();
    }
}
