using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Kintsugi.WebApi.Controllers;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.Tests.WebApi;

/// <summary>Both halves of the agent-route checklist for <c>GET /api/wifi-networks</c> and <c>POST /api/wifi-results</c>,
/// and the admin gate on the screen's routes. The GET response carries a passphrase, so losing either half matters.</summary>
public class WifiAgentRouteTests : IClassFixture<ControllerRouteGateTests.RouteTableFactory>
{
    private readonly ControllerRouteGateTests.RouteTableFactory _factory;

    public WifiAgentRouteTests(ControllerRouteGateTests.RouteTableFactory factory) => _factory = factory;

    [Theory]
    [InlineData("api/wifi-networks", "GET")]
    [InlineData("api/wifi-results", "POST")]
    public void TheAgentRoutesCarryRequireAgentIdentity(string pattern, string method)
    {
        var endpoint = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText?.TrimStart('/') == pattern
                && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) == true);

        Assert.NotNull(endpoint.Metadata.GetMetadata<RequireAgentIdentityAttribute>());
    }

    [Theory]
    [InlineData("/api/wifi-networks")]
    [InlineData("/api/Wifi-Networks/")]
    [InlineData("/api/wifi-results")]
    [InlineData("/api/WIFI-RESULTS/")]
    public void NginxRequiresAFleetCertificateOnTheAgentRoutes(string path)
    {
        var agentLocation = Regex.Match(NginxConf(), @"location ~\* (\^/api/\(host\|[^ ]+) \{");
        Assert.True(agentLocation.Success, "the agent-certificate location was not found in nginx/default.conf");

        var regex = new Regex(agentLocation.Groups[1].Value, RegexOptions.IgnoreCase);
        Assert.Matches(regex, path);
        Assert.DoesNotMatch(regex, "/api/admin/wifi-networks");
    }

    [Fact]
    public void TheRootClaudeMd_QuotesTheSameRegex()
    {
        var root = File.ReadAllText(Path.Combine(RepoRoot(), "CLAUDE.md"));
        Assert.Contains("wifi-networks|wifi-results", root);
    }

    [Fact]
    public void TheScreensRoutes_AreAdminOnly_UnderApiAdmin()
    {
        Assert.NotNull(typeof(AdminWifiNetworksController).GetCustomAttribute<RequireAdminSessionAttribute>());
        Assert.Equal("api/admin", typeof(AdminWifiNetworksController).GetCustomAttribute<RouteAttribute>()!.Template);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Kintsugi.sln")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }

    private static string NginxConf() => File.ReadAllText(Path.Combine(RepoRoot(), "nginx", "default.conf"));
}
