using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.FalconRepair;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The CrowdStrike repair route (IP-1342): an administrator's click on one PC, and its state. Admin-session routes under
/// <c>/api/admin/</c>, so no nginx regex change: a browser drives them. The POST is the only way a route starts.
/// </summary>
[ApiController]
[Produces("application/json")]
[RequireAdminSession]
public class AdminFalconRepairRouteController : ControllerBase
{
    private readonly ISender _sender;

    public AdminFalconRepairRouteController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet("api/admin/hosts/{id:guid}/falcon-repair-route")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FalconRepairRouteStatusDto>> Get(Guid id, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetFalconRepairRouteQuery(id), cancellationToken));

    [HttpPost("api/admin/hosts/{id:guid}/falcon-repair-route")]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<FalconRepairRouteDto>> Start(Guid id, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new RequestFalconRepairRouteCommand(id, AdminRemoteControlController.DescribeRequester(User)), cancellationToken));

    /// <summary>Stops the route on this PC. It then cleans up on the next pass; CrowdStrike is put back if it had been removed.</summary>
    [HttpPost("api/admin/hosts/{id:guid}/falcon-repair-route/cancel")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<FalconRepairRouteDto>> Cancel(Guid id, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new CancelFalconRepairRouteCommand(id, AdminRemoteControlController.DescribeRequester(User)), cancellationToken));

    /// <summary>Closes a failed route that can never finish (the PC is gone). CrowdStrike may still be missing from it; who and when is recorded.</summary>
    [HttpPost("api/admin/hosts/{id:guid}/falcon-repair-route/close")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<FalconRepairRouteDto>> Close(Guid id, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new CloseFalconRepairRouteCommand(id, AdminRemoteControlController.DescribeRequester(User)), cancellationToken));

    /// <summary>The two Falcon scopes a route needs, and the last time Falcon said one was missing. For the Falcon settings screen.</summary>
    [HttpGet("api/admin/falcon-repair-route-scopes")]
    public async Task<ActionResult<FalconRepairScopesDto>> Scopes(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetFalconRepairScopesQuery(), cancellationToken));
}
