using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Kintsugi.WebApi.Controllers;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.Tests.WebApi;

/// <summary>
/// Both halves of the agent-route checklist for <c>GET /api/printers</c> and <c>POST /api/printer-results</c>, the
/// certificate gate on the driver download, and the admin gate on the screen's routes. Nothing else checks any of them.
/// </summary>
public class PrinterAgentRouteTests : IClassFixture<ControllerRouteGateTests.RouteTableFactory>
{
    private readonly ControllerRouteGateTests.RouteTableFactory _factory;

    public PrinterAgentRouteTests(ControllerRouteGateTests.RouteTableFactory factory) => _factory = factory;

    [Theory]
    [InlineData("api/printers", "GET")]
    [InlineData("api/printer-results", "POST")]
    public void TheAgentRoutesCarryRequireAgentIdentity(string pattern, string method)
    {
        var endpoint = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText?.TrimStart('/') == pattern
                && e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods.Contains(method) == true);

        Assert.NotNull(endpoint.Metadata.GetMetadata<RequireAgentIdentityAttribute>());
    }

    [Theory]
    [InlineData("/api/printers")]
    [InlineData("/api/Printers/")]
    [InlineData("/api/printer-results")]
    [InlineData("/api/PRINTER-RESULTS/")]
    public void NginxRequiresAFleetCertificateOnTheAgentRoutes(string path)
    {
        var agentLocation = Regex.Match(NginxConf(), @"location ~\* (\^/api/\(host\|[^ ]+) \{");
        Assert.True(agentLocation.Success, "the agent-certificate location was not found in nginx/default.conf");

        var regex = new Regex(agentLocation.Groups[1].Value, RegexOptions.IgnoreCase);
        Assert.Matches(regex, path);
        Assert.DoesNotMatch(regex, "/api/admin/printers");
    }

    [Fact]
    public void TheDriverDownload_RequiresAnAgentCertificate_AndNginxAsksForOneToo()
    {
        Assert.NotNull(typeof(PrinterDriverPackagesController).GetCustomAttribute<RequireAgentCertificateAttribute>());

        var conf = NginxConf();
        var start = conf.IndexOf("location ^~ /api/agent-packages/printer-drivers {", StringComparison.Ordinal);
        Assert.True(start >= 0, "nginx has no location for /api/agent-packages/printer-drivers");
        var block = conf[start..conf.IndexOf('}', conf.IndexOf("proxy_read_timeout", start, StringComparison.Ordinal))];
        Assert.Contains("if ($ssl_client_verify != SUCCESS)", block);
        Assert.Contains("proxy_set_header X-Agent-Cert-Verified $ssl_client_verify;", block);
    }

    [Fact]
    public void TheScreensRoutes_AreAdminOnly_UnderApiAdmin()
    {
        Assert.NotNull(typeof(AdminPrintersController).GetCustomAttribute<RequireAdminSessionAttribute>());
        Assert.Equal("api/admin", typeof(AdminPrintersController).GetCustomAttribute<RouteAttribute>()!.Template);
    }

    private static string NginxConf()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Kintsugi.sln")))
        {
            directory = directory.Parent;
        }

        return File.ReadAllText(Path.Combine(directory!.FullName, "nginx", "default.conf"));
    }
}
