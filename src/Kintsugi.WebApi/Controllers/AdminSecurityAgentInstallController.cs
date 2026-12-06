using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.SecurityAgentInstall;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The install policy (kill switch, pinned versions, hourly limit), a host's install attempts, and clearing the flag on a
/// job somebody has looked at. All admin-session routes, outside nginx's agent regex.
/// </summary>
[ApiController]
[Produces("application/json")]
[RequireAdminSession]
public class AdminSecurityAgentInstallController : ControllerBase
{
    private readonly ISender _sender;

    public AdminSecurityAgentInstallController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet("api/admin/security-agent-install-policy")]
    public async Task<ActionResult<SecurityAgentInstallPolicyDto>> GetPolicy(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetSecurityAgentInstallPolicyQuery(), cancellationToken));

    [HttpPut("api/admin/security-agent-install-policy")]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SecurityAgentInstallPolicyDto>> UpdatePolicy(UpdateSecurityAgentInstallPolicyCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));

    [HttpGet("api/hosts/{id:guid}/security-agent-installs")]
    public async Task<ActionResult<IReadOnlyList<SecurityAgentInstallJobDto>>> GetForHost(Guid id, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetHostSecurityAgentInstallsQuery(id), cancellationToken));

    [HttpPost("api/admin/security-agent-installs/{id:guid}/clear-flag")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ClearFlag(Guid id, CancellationToken cancellationToken)
    {
        await _sender.Send(new ClearSecurityAgentInstallFlagCommand(id), cancellationToken);
        return NoContent();
    }
}
