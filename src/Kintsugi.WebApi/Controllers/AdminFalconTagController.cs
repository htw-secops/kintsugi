using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.FalconTagging;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>The Falcon tagging policy (off by default) and how the last run went. Admin-session routes, outside nginx's agent regex.</summary>
[ApiController]
[Produces("application/json")]
[RequireAdminSession]
public class AdminFalconTagController : ControllerBase
{
    private readonly ISender _sender;

    public AdminFalconTagController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet("api/admin/falcon-tag-policy")]
    public async Task<ActionResult<FalconTagPolicyDto>> Get(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetFalconTagPolicyQuery(), cancellationToken));

    [HttpPut("api/admin/falcon-tag-policy")]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<FalconTagPolicyDto>> Update(UpdateFalconTagPolicyCommand command, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(command, cancellationToken));
}
