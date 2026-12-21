using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Remediation;
using Kintsugi.Application.Remediation.Commands;
using Kintsugi.Application.Remediation.Queries;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The Remediation screen: what to fix first, worked out from the CVE, exploited-CVE, script and patching data the
/// other screens hold, and who started or finished each task.
/// </summary>
/// <remarks>Under <c>api/admin</c> and behind <c>[RequireAdminSession]</c>: it records which administrator took a task.</remarks>
[ApiController]
[Route("api/admin/remediation")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminRemediationController : ControllerBase
{
    private readonly ISender _sender;

    public AdminRemediationController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet]
    [ProducesResponseType(typeof(RemediationDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<RemediationDto>> Get(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetRemediationQuery(), cancellationToken));

    /// <summary>Runs the check now, the same one that runs every three hours, and answers with the fresh list.</summary>
    [HttpPost("check")]
    [ProducesResponseType(typeof(RemediationDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<RemediationDto>> Check(CancellationToken cancellationToken)
    {
        await _sender.Send(new RunRemediationCheckCommand(), cancellationToken);
        return Ok(await _sender.Send(new GetRemediationQuery(), cancellationToken));
    }

    public record StatusRequest(string Key, string Title, string Kind, string Action);

    /// <summary>Start a task, mark it done, or reopen it ("start", "done", "reopen").</summary>
    [HttpPost("status")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SetStatus([FromBody] StatusRequest request, CancellationToken cancellationToken)
    {
        await _sender.Send(
            new SetRemediationStatusCommand(request.Key, request.Title, request.Kind, request.Action, AdminRemoteControlController.DescribeRequester(User)),
            cancellationToken);
        return NoContent();
    }
}
