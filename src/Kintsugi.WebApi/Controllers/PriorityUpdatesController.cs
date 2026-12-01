using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.VulnerabilitySources.Queries;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The KBs that close a known-exploited vulnerability somewhere in the fleet, for the Windows agent to download and
/// install first. It only changes the order: an update still has to be one the agent would install anyway.
/// </summary>
/// <remarks>
/// Added to nginx's exact-match agent regex, like <c>/api/security-agent-providers</c>.
/// <c>RequireAgentCertificate</c> and not <c>RequireAgentIdentity</c>: the answer is the same for every host and the
/// request carries no serial number. Public KB numbers only.
/// </remarks>
[ApiController]
[Route("api/priority-updates")]
[Produces("application/json")]
public class PriorityUpdatesController : ControllerBase
{
    private readonly ISender _sender;

    public PriorityUpdatesController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet]
    [RequireAgentCertificate]
    [ProducesResponseType(typeof(PriorityUpdatesDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<PriorityUpdatesDto>> Get(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetPriorityUpdatesQuery(), cancellationToken));
}
