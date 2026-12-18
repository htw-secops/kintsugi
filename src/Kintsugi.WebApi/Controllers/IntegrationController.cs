using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Kintsugi.Application.AssetRegister.Queries.GetIntegrationHostHealth;
using Kintsugi.Application.Horizon.Queries.GetHorizonCompliance;
using Kintsugi.Application.Horizon.Queries.GetHorizonFleet;
using Kintsugi.Application.Horizon.Queries.GetVendorCveAlerts;
using Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;
using Kintsugi.Application.Hosts.Commands.RemoveHostBySerial;
using Kintsugi.WebApi.Filters;
using Kintsugi.WebApi.Security;

namespace Kintsugi.WebApi.Controllers;

/// <summary>
/// Routes another system calls with its own Google-signed ID token (IP-1011). Six today: host health, read by the
/// asset register; the Horizon compliance and fleet feeds; the vendor CVE alerts; known-exploited findings; and host
/// removal by serial (IP-1257), the one that changes anything, called by GW Tools' device decommission.
/// </summary>
/// <remarks>
/// <para>
/// <c>[RequireIntegrationCaller]</c> is per action, deliberately not on the class, so a route added here later is
/// ungated until someone decides it should be readable by an integration caller — and
/// <c>ControllerRouteGateTests</c> fails on an ungated route.
/// </para>
/// <para>
/// nginx gives this route an exact <c>=</c> location of its own, GET only (POST for host-removal), cookies dropped, both agent-certificate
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
    private readonly ILogger<IntegrationController> _logger;

    public IntegrationController(ISender sender, ILogger<IntegrationController> logger)
    {
        _sender = sender;
        _logger = logger;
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

    /// <summary>Fleet totals for Horizon. The same caller list as compliance, with no device identifiers.</summary>
    [HttpGet("horizon-fleet")]
    [RequireIntegrationCaller(RequireIntegrationCallerAttribute.CallerList.HorizonCompliance)]
    [EnableRateLimiting(IntegrationRateLimit.PolicyName)]
    [ProducesResponseType(typeof(HorizonFleet), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<HorizonFleet>> HorizonFleetSummary(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetHorizonFleetQuery(), cancellationToken));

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

    /// <summary>Kintsugi's native known-exploited findings, one row per managed serial and CVE. Its own caller
    /// list: being allowed host health does not allow this.</summary>
    [HttpGet("kev-findings")]
    [RequireIntegrationCaller(RequireIntegrationCallerAttribute.CallerList.KevFindings)]
    [EnableRateLimiting(IntegrationRateLimit.PolicyName)]
    [ProducesResponseType(typeof(IntegrationKevFindingsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<IntegrationKevFindingsResponse>> KevFindings(CancellationToken cancellationToken) =>
        Ok(await _sender.Send(new GetIntegrationKevFindingsQuery(), cancellationToken));

    /// <summary>
    /// Asks Kintsugi to remove one device by serial (IP-1257), for GW Tools' decommission: the same soft delete as the Hosts
    /// screen's delete, so a still-running agent uninstalls itself. Always 200 once the caller is accepted, with
    /// <c>result</c> one of <c>removal_requested</c>, <c>already_removed</c>, <c>not_found</c>, <c>server_refused</c>: nginx
    /// answers every unknown path under <c>/api/integration</c> with 404, so a 404 could not tell "no such host" from "route
    /// not deployed". Its own caller list, the most sensitive of them: being allowed to read does not allow this.
    /// </summary>
    [HttpPost("host-removal")]
    [RequireIntegrationCaller(RequireIntegrationCallerAttribute.CallerList.HostRemoval)]
    [EnableRateLimiting(IntegrationRateLimit.PolicyName)]
    [ProducesResponseType(typeof(HostRemovalResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<HostRemovalResponse>> HostRemoval([FromBody] HostRemovalRequest request, CancellationToken cancellationToken)
    {
        // The serial is nullable here on purpose: a missing one must reach the caller gate first (401) and the validator
        // second (400), not be answered by MVC's own model validation before the gate runs.
        var outcome = await _sender.Send(new RemoveHostBySerialCommand(request.Serial), cancellationToken);

        // One audit line beside the attribute's own (event 1011): what was asked and what became of it. No person, no token.
        _logger.LogInformation("Host removal by serial: {Serial} -> {Result}, host {HostId}", outcome.Serial, outcome.Result, outcome.HostId?.ToString() ?? "(none)");
        return Ok(outcome.ToResponse());
    }
}

/// <summary>The body of <c>POST /api/integration/v1/host-removal</c>.</summary>
public sealed record HostRemovalRequest(string? Serial);
