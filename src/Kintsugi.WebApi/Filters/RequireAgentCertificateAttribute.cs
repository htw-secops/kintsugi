using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Kintsugi.WebApi.Filters;

/// <summary>
/// For an agent route that has no host to bind the caller to: requires only that nginx verified a
/// fleet certificate on this request (<see cref="RequireAgentIdentityAttribute.NginxVerifiedACertificate"/>),
/// without comparing its CN with a claimed serial number.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Controllers.WindowsRepairMediaController"/> is the case: the Windows repair ISO is the same for every host
/// in a language, so binding the caller to one host would add nothing, and there is no serial number to compare.
/// What matters is that the caller is an enrolled agent rather than anyone who can reach the server, since an
/// anonymous 7 GB download is an egress bill. Written by Juan Roman for <c>GET /api/patching-policy</c> (f0c01637,
/// not yet on main), whose agents poll with no <c>?serialNumber=</c>.
/// </para>
/// <para>
/// Like <see cref="RequireAgentIdentityAttribute"/>, this is the application's half of a check nginx makes first (here,
/// the <c>/api/agent-packages/windows-media</c> location), so the route does not rely on nginx alone.
/// </para>
/// </remarks>
public class RequireAgentCertificateAttribute : ActionFilterAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!RequireAgentIdentityAttribute.NginxVerifiedACertificate(context.HttpContext.Request))
        {
            context.Result = new ObjectResult(new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = "Request not authorized.",
                Detail = "A verified agent client certificate is required."
            })
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
            return;
        }

        base.OnActionExecuting(context);
    }
}
