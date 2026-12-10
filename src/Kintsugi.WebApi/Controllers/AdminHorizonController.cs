using MediatR;
using Microsoft.AspNetCore.Mvc;
using Kintsugi.Application.Horizon.Queries.GetHorizonCompliance;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// The compliance feed for the Horizon board report: one row per device, keyed by serial number.
/// </summary>
/// <remarks>
/// Under <c>api/admin</c> and behind <c>[RequireAdminSession]</c>, so nginx's agent regex can never match it and nothing
/// anonymous reaches it. That also means a script cannot call it. Horizon reads the same rows from
/// <c>GET /api/integration/v1/horizon-compliance</c> (<see cref="IntegrationController"/>), with its own Google ID token
/// from a caller named on Settings > Asset Register; there is no other machine-to-machine credential.
/// </remarks>
[ApiController]
[Route("api/admin/horizon")]
[Produces("application/json")]
[RequireAdminSession]
public class AdminHorizonController : ControllerBase
{
    private readonly ISender _sender;

    public AdminHorizonController(ISender sender)
    {
        _sender = sender;
    }

    [HttpGet("compliance")]
    [ProducesResponseType(typeof(IReadOnlyList<HorizonComplianceRow>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<HorizonComplianceRow>>> Compliance(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetHorizonComplianceQuery(), cancellationToken));
}
