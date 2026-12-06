using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.VulnerabilitySources.Queries;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The browsers on this host with an open known-exploited finding, and the version that fixes each. Read-only.
/// </summary>
/// <remarks>
/// Route registered here and <b>added to nginx's exact-match agent regex in <c>nginx/default.conf</c></b>.
/// <c>[RequireAgentIdentity]</c> ties the question to the host the certificate belongs to, so one host cannot read
/// another's findings.
/// </remarks>
[ApiController]
[Produces("application/json")]
public class BrowserUpdatesController : ControllerBase
{
    private readonly ISender _sender;

    public BrowserUpdatesController(ISender sender)
    {
        _sender = sender;
    }

    [HttpPost("/api/browser-updates")]
    [RequireAgentIdentity]
    [ProducesResponseType(typeof(BrowserUpdatesDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BrowserUpdatesDto>> Get(GetBrowserUpdatesQuery query, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(query, cancellationToken));
}
