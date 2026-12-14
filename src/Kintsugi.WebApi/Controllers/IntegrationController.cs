using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Kintsugi.Application.AssetRegister.Queries.GetIntegrationHostHealth;
using Kintsugi.Application.Horizon.Queries.GetHorizonCompliance;
using Kintsugi.Application.Horizon.Queries.GetVendorCveAlerts;
using Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;
using Kintsugi.WebApi.Filters;
using Kintsugi.WebApi.Security;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// Routes another system calls with its own Google-signed ID token (IP-1011). Four today: host health, read by the
/// asset register, the Horizon compliance feed and the vendor CVE alerts, read by Horizon, and the known-exploited findings.
/// </summary>
/// <remarks>
/// <para>
/// <c>[RequireIntegrationCaller]</c> is per action, deliberately not on the class, so a route added here later is
/// ungated until someone decides it should be readable by an integration caller — and
/// <c>ControllerRouteGateTests</c> fails on an ungated route.
/// </para>
/// <para>
/// nginx gives this route an exact <c>=</c> location of its own, GET only, cookies dropped, both agent-certificate
/// headers cleared, and answers every other spelling under <c>/api/integration</c> with 404 — so a new route here
/// also needs a deliberate nginx location before it is reachable at all. See <c>nginx/default.conf</c>.
/// </para>
/// </remarks>
[ApiController]
[Route("api/integration/v1")]
[Produces("application/json")]
public class IntegrationController : ControllerBase
{
    private readonly ISender _sender;

    public IntegrationController(ISender sender)
    {
        _sender = sender;
    }

    /// <summary>Every host's agent and OS-update state, keyed by serial, with a deep link to each.</summary>
    [HttpGet("host-health")]
    [RequireIntegrationCaller(RequireIntegrationCallerAttribute.CallerList.HostHealth)]
    [EnableRateLimiting(IntegrationRateLimit.PolicyName)]
    [ProducesResponseType(typeof(IntegrationHostHealthResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<IntegrationHostHealthResponse>> HostHealth(CancellationToken cancellationToken) =>
        // The caller reached this server through nginx, so after UseForwardedHeaders this is the public address the
        // deep links must name, not the container's own.
        Ok(await _sender.Send(new GetIntegrationHostHealthQuery($"{Request.Scheme}://{Request.Host}/hosts"), cancellationToken));

    /// <summary>
    /// One row per device for the Horizon board report: serial, hostname, the full running build, the patch verdict,
    /// whether a restart is pending and the last check-in. The same rows as <c>GET /api/admin/horizon/compliance</c>,
    /// which needs an administrator's session; this one is for Horizon's own service account, on its own caller list.
    /// </summary>
    [HttpGet("horizon-compliance")]
    [RequireIntegrationCaller(RequireIntegrationCallerAttribute.CallerList.HorizonCompliance)]
    [EnableRateLimiting(IntegrationRateLimit.PolicyName)]
    [ProducesResponseType(typeof(IReadOnlyList<HorizonComplianceRow>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<IReadOnlyList<HorizonComplianceRow>>> HorizonCompliance(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetHorizonComplianceQuery(), cancellationToken));

    /// <summary>
    /// The CVEs CISA has listed as exploited since <paramref name="since"/> (the last 14 days when it is left out), each with
    /// the vendor and product CISA names and whether anything on this fleet is affected. For Horizon, which matches the vendor
    /// to its own vendor list and tells it. On Horizon's caller list, like the compliance feed: the answer is CISA's public
    /// catalogue plus one yes or no per CVE, and names no device.
    /// </summary>
    [HttpGet("vendor-cve-alerts")]
    [RequireIntegrationCaller(RequireIntegrationCallerAttribute.CallerList.HorizonCompliance)]
    [EnableRateLimiting(IntegrationRateLimit.PolicyName)]
    [ProducesResponseType(typeof(VendorCveAlertsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<VendorCveAlertsResponse>> VendorCveAlerts(
        [FromQuery] DateTimeOffset? since, CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetVendorCveAlertsQuery(since), cancellationToken));

    /// <summary>Every known-exploited finding the vulnerability source holds, one row per device and CVE. Its own caller
    /// list: being allowed host health does not allow this.</summary>
    [HttpGet("kev-findings")]
    [RequireIntegrationCaller(RequireIntegrationCallerAttribute.CallerList.KevFindings)]
    [EnableRateLimiting(IntegrationRateLimit.PolicyName)]
    [ProducesResponseType(typeof(IntegrationKevFindingsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<IntegrationKevFindingsResponse>> KevFindings(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetIntegrationKevFindingsQuery(), cancellationToken));
}
