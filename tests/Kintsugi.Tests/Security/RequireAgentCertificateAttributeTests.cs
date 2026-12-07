using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Kintsugi.WebApi.Controllers;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.Tests.Security;

/// <summary>
/// The certificate-only check for an agent route with no host to bind the caller to (the Windows repair media): an
/// enrolled agent gets through with no serial number in the request, and nobody else does, whatever headers they send.
/// Written by Juan Roman for <c>GET /api/patching-policy</c> (f0c01637), which has not reached main.
/// </summary>
public class RequireAgentCertificateAttributeTests
{
    private static ActionExecutingContext CreateContext(string? cn, string? verified)
    {
        var httpContext = new DefaultHttpContext();
        if (cn is not null)
        {
            httpContext.Request.Headers[RequireAgentIdentityAttribute.CertificateCnHeader] = cn;
        }

        if (verified is not null)
        {
            httpContext.Request.Headers[RequireAgentIdentityAttribute.CertificateVerifiedHeader] = verified;
        }

        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        return new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), controller: new object());
    }

    // No serial number anywhere in the arguments: the repair media routes take none.
    [Fact]
    public void VerifiedCertificate_WithNoSerialNumber_IsAllowedThrough()
    {
        var context = CreateContext("SERIAL-123", "SUCCESS");

        new RequireAgentCertificateAttribute().OnActionExecuting(context);

        Assert.Null(context.Result);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("SERIAL-123", null)]
    [InlineData("SERIAL-123", "NONE")]
    [InlineData("SERIAL-123", "FAILED:certificate has expired")]
    [InlineData(null, "SUCCESS")]
    [InlineData("", "SUCCESS")]
    public void WithoutAVerifiedCertificate_IsRejectedWith403(string? cn, string? verified)
    {
        var context = CreateContext(cn, verified);

        new RequireAgentCertificateAttribute().OnActionExecuting(context);

        Assert.Equal(StatusCodes.Status403Forbidden, (context.Result as ObjectResult)?.StatusCode);
    }

    // nginx's own location requires the certificate too; this is the application's half, so the routes do not rely on
    // nginx alone.
    [Fact]
    public void TheRepairMediaRoutes_RequireAnAgentCertificate()
    {
        Assert.NotNull(typeof(WindowsRepairMediaController).GetCustomAttribute<RequireAgentCertificateAttribute>());
    }

    [Fact]
    public void TheMakerBiosRoutes_RequireAnAgentCertificate_AndNginxAsksForOneToo()
    {
        Assert.NotNull(typeof(MakerBiosController).GetCustomAttribute<RequireAgentCertificateAttribute>());

        var conf = File.ReadAllText(Path.Combine(RepoRoot(), "nginx", "default.conf"));
        var start = conf.IndexOf("location ^~ /api/agent-packages/maker-bios {", StringComparison.Ordinal);
        Assert.True(start >= 0, "nginx has no location for /api/agent-packages/maker-bios");
        var block = conf[start..conf.IndexOf('}', conf.IndexOf("proxy_read_timeout", start, StringComparison.Ordinal))];
        Assert.Contains("if ($ssl_client_verify != SUCCESS)", block);
        Assert.Contains("proxy_set_header X-Agent-Cert-Verified $ssl_client_verify;", block);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Kintsugi.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Kintsugi.sln not found above the test binaries.");
    }
}
