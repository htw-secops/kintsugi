using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.SecurityAgents.Commands.ReportSecurityAgents;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The agent's report of which security agents (CrowdStrike Falcon, ...) are on the host and how they are.
/// </summary>
/// <remarks>
/// Route registered here and <b>added to nginx's exact-match agent regex in <c>nginx/default.conf</c></b>:
/// without that edit the route is reachable with no client certificate at all, and nothing in this file
/// would say so. <c>[RequireAgentIdentity]</c> then ties the report to the host the certificate belongs to.
/// </remarks>
[ApiController]
[Produces("application/json")]
public class HostSecurityAgentsController : ControllerBase
{
    private readonly ISender _sender;

    public HostSecurityAgentsController(ISender sender)
    {
        _sender = sender;
    }

    [HttpPost("/api/security-agents")]
    [RequireAgentIdentity]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Report(ReportSecurityAgentsCommand command, CancellationToken cancellationToken)
    {
        await _sender.Send(command, cancellationToken);
        return NoContent();
    }
}
