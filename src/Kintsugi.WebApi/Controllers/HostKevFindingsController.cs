using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.VulnerabilitySources.Queries;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>One device's open known-exploited findings, the fixing KB and the mismatch status, for its page.</summary>
[ApiController]
[Route("api/hosts/{id:guid}/kev-findings")]
[Produces("application/json")]
[RequireAdminSession]
public class HostKevFindingsController : ControllerBase
{
    private readonly ISender _sender;

    public HostKevFindingsController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet]
    [ProducesResponseType(typeof(HostKevFindingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<HostKevFindingsDto>> Get(Guid id, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetHostKevFindingsQuery(id), cancellationToken));
}
