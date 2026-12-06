using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.SecurityAgentInstall;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// An agent installing a missing security agent: <c>next</c> (is there a job for me?), <c>claim</c> (my pre-checks passed;
/// give me the customer id), <c>installer</c> (the file) and <c>report</c> (how it went).
/// </summary>
/// <remarks>
/// All four are in nginx's exact-match agent regex (<c>security-agent-install/(next|claim|installer|report)</c>) and carry
/// <c>[RequireAgentIdentity]</c>, so a request is tied to the host the certificate belongs to. Only <c>claim</c> ever
/// returns the customer id or the provisioning token; neither is logged, stored on a job or returned by any other route.
/// Agents download from here, over the same authenticated channel, never from the vendor.
/// </remarks>
[ApiController]
[Route("api/security-agent-install")]
[Produces("application/json")]
public class SecurityAgentInstallController : ControllerBase
{
    private readonly ISender _sender;

    public SecurityAgentInstallController(ISender sender)
    {
        _sender = sender;
    }

    [HttpPost("next")]
    [RequireAgentIdentity]
    [ProducesResponseType(typeof(NextInstallDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<NextInstallDto>> Next(NextSecurityAgentInstallCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));

    [HttpPost("claim")]
    [RequireAgentIdentity]
    [ProducesResponseType(typeof(ClaimInstallDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<ClaimInstallDto>> Claim(ClaimSecurityAgentInstallCommand command, CancellationToken cancellationToken)
    {
        // The answer holds a secret: no caching anywhere between here and the agent.
        Response.Headers.CacheControl = "no-store";
        return Ok(await _sender.Send(command, cancellationToken));
    }

    [HttpPost("installer")]
    [RequireAgentIdentity]
    [Produces("application/octet-stream")]
    [ProducesResponseType(typeof(FileStreamResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> Installer(GetSecurityAgentInstallerQuery query, CancellationToken cancellationToken)
    {
        var file = await _sender.Send(query, cancellationToken);
        Response.Headers["X-Content-SHA256"] = file.Sha256;
        return File(file.Content, "application/octet-stream");
    }

    [HttpPost("report")]
    [RequireAgentIdentity]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Report(ReportSecurityAgentInstallCommand command, CancellationToken cancellationToken)
    {
        await _sender.Send(command, cancellationToken);
        return NoContent();
    }
}
