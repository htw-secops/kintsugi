using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.WebApi.Security;

namespace Kintsugi.WebApi.Filters;

/// <summary>
/// Requires a Google-signed ID token from an allowed integration caller (IP-1011): another system reading this server
/// with its own Workload Identity, never a person and never an agent. Today that is the asset register reading host
/// health and Horizon reading the compliance feed, each against its own caller list.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The token is checked here and nowhere else, and that is what keeps it to this route.</strong> It is not an
/// authentication scheme: nothing turns it into <c>HttpContext.User</c>, so a valid token is worth nothing to
/// <see cref="RequireAdminSessionAttribute"/> (which reads the session cookie) or to
/// <see cref="RequireAgentIdentityAttribute"/> (which reads nginx's verified client certificate). An integration caller
/// can therefore reach exactly the actions that carry this attribute — admin, remote control, script, agent and upgrade
/// routes all refuse it, which <c>IntegrationCallerRouteTests</c> pins. nginx also drops the <c>Cookie</c> header on
/// this route's location, so a browser session cannot ride along either.
/// </para>
/// <para>
/// The order is cheapest first, and every refusal is the same bare 401, since a reason would tell a prober which check
/// it passed: no settings, no audience or no callers saved (refuse everyone — there is no "any caller" mode); no bearer
/// token; a token that does not verify for the saved audience (<see cref="GoogleIdTokenVerifier"/>: signature, issuer,
/// audience, lifetime); <c>email_verified</c> not true; an email not on the route's caller list (<see cref="AssetRegisterSettings.HealthCallers"/> or <see cref="AssetRegisterSettings.HorizonCallers"/>).
/// </para>
/// <para>
/// <strong>Every call is audited, refusals included</strong>, as one log line under <see cref="AuditEvent"/> naming the
/// route, the source address, the caller's email when the token got that far, and the outcome or the reason refused.
/// Never the token. This server has no audit log of its own yet (Settings &gt; Auditing ships nothing so far — see
/// <c>src/CLAUDE.md</c>), so the server log is the record; on Google Cloud that is Cloud Logging.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequireIntegrationCallerAttribute : ActionFilterAttribute
{
    /// <summary>Which caller list a route checks. Each route must name one (there is no default, so a new route cannot quietly get the host-health callers), so being on one list never opens another route.</summary>
    public enum CallerList
    {
        HostHealth,
        HorizonCompliance,
        KevFindings,
        HostRemoval,
    }

    public RequireIntegrationCallerAttribute(CallerList list)
    {
        List = list;
    }

    public CallerList List { get; }

    public static readonly EventId AuditEvent = new(1011, "IntegrationCall");

    /// <summary>Where an allowed call's caller email is left for the action, should it need it.</summary>
    public const string CallerItem = "IntegrationCaller";

    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger<RequireIntegrationCallerAttribute>();
        var route = http.Request.Path.Value;
        var from = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        var (caller, refusal) = await DecideAsync(http, List);
        if (refusal is not null)
        {
            logger.LogWarning(AuditEvent, "Integration call refused: {Route} from {RemoteAddress}, caller {Caller}: {Reason}",
                route, from, caller ?? "(not identified)", refusal);
            http.Response.Headers.WWWAuthenticate = "Bearer";
            context.Result = new StatusCodeResult(StatusCodes.Status401Unauthorized);
            return;
        }

        http.Items[CallerItem] = caller;
        var executed = await next();
        logger.LogInformation(AuditEvent, "Integration call answered: {Route} from {RemoteAddress}, caller {Caller}, HTTP {Status}",
            route, from, caller, executed.Exception is null ? (executed.Result as IStatusCodeActionResult)?.StatusCode ?? 200 : 500);
    }

    private static async Task<(string? Caller, string? Refusal)> DecideAsync(HttpContext http, CallerList list)
    {
        var settings = await http.RequestServices.GetRequiredService<IAssetRegisterSettingsRepository>().GetAsync(http.RequestAborted);
        var callers = list switch
        {
            CallerList.HorizonCompliance => settings?.HorizonCallerList,
            CallerList.KevFindings => settings?.KevCallerList,
            CallerList.HostRemoval => settings?.RemovalCallerList,
            CallerList.HostHealth => settings?.HealthCallerList,
            _ => null, // a new CallerList value without its own arm refuses everyone
        };
        if (settings?.HealthAudience is null || callers is null || callers.Count == 0)
        {
            return (null, "no audience or callers are configured for this route");
        }

        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || header.Length <= "Bearer ".Length)
        {
            return (null, "no bearer token");
        }

        var verified = await http.RequestServices.GetRequiredService<IIdTokenVerifier>()
            .VerifyAsync(header["Bearer ".Length..].Trim(), settings.HealthAudience, http.RequestAborted);
        if (verified is null)
        {
            return (null, "the token did not verify (signature, issuer, audience or expiry)");
        }

        if (!verified.EmailVerified)
        {
            return (verified.Email, "the token's email is not verified");
        }

        var allowed = list switch
        {
            CallerList.HorizonCompliance => settings.IsHorizonCaller(verified.Email),
            CallerList.KevFindings => settings.IsKevCaller(verified.Email),
            CallerList.HostRemoval => settings.IsRemovalCaller(verified.Email),
            CallerList.HostHealth => settings.IsHealthCaller(verified.Email),
            _ => false,
        };
        return allowed
            ? (verified.Email, null)
            : (verified.Email, "the caller is not on the allowed list");
    }
}
