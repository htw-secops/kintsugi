using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.SecurityAgents.Queries.GetSecurityAgentProviders;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The security agent providers that are defined in server configuration, for the agents to check alongside the
/// ones built into them. Read-only checks only (service, registry key, path, process): see
/// <c>SecurityAgentExpectations.Definitions</c>.
/// </summary>
/// <remarks>
/// Added to nginx's exact-match agent regex, like <c>/api/patching-policy</c>. <see cref="RequireAgentCertificateAttribute"/>
/// and not <c>RequireAgentIdentity</c>: the answer is the same for every host and the request carries no serial number.
/// </remarks>
[ApiController]
[Route("api/security-agent-providers")]
[Produces("application/json")]
public class SecurityAgentProvidersController : ControllerBase
{
    private readonly ISender _sender;

    public SecurityAgentProvidersController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet]
    [RequireAgentCertificate]
    [ProducesResponseType(typeof(SecurityAgentProvidersDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<SecurityAgentProvidersDto>> Get(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetSecurityAgentProvidersQuery(), cancellationToken));
}
