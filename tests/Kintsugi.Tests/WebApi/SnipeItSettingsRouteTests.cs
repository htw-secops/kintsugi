using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.Tests.WebApi;

/// <summary>
/// The route checklist for <c>/api/admin/snipe-it-settings</c> and everything under it (IP-1136): each carries
/// <c>[RequireAdminSession]</c> (the PUT stores the Snipe token, and options and sync spend it), none is inside nginx's
/// agent-certificate regex, and nginx proxies them through the general <c>/api</c> location above the SPA fallback.
/// </summary>
public class SnipeItSettingsRouteTests : IClassFixture<ControllerRouteGateTests.RouteTableFactory>
{
    private const string Pattern = "api/admin/snipe-it-settings";

    private readonly ControllerRouteGateTests.RouteTableFactory _factory;

    public SnipeItSettingsRouteTests(ControllerRouteGateTests.RouteTableFactory factory) => _factory = factory;

    [Theory]
    [InlineData("", "GET")]
    [InlineData("", "PUT")]
    [InlineData("/options", "GET")]
    [InlineData("/allow-next-run", "POST")]
    [InlineData("/sync", "POST")]
    [InlineData("/sync-status", "GET")]
    public void TheRouteCarriesRequireAdminSession(string suffix, string method)
    {
        var endpoint = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText?.TrimStart('/') == Pattern + suffix
                && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) == true);

        Assert.NotNull(endpoint.Metadata.GetMetadata<RequireAdminSessionAttribute>());
    }

    [Fact]
    public void NginxProxiesTheRoute_OutsideTheAgentRegex_AboveTheSpaFallback()
    {
        var config = NginxConfig.Read();

        Assert.DoesNotMatch(NginxConfig.AgentRegex(config), "/" + Pattern);
        Assert.DoesNotMatch(NginxConfig.AgentRegex(config), "/" + Pattern + "/sync");
        Assert.True(NginxConfig.ApiLocationPrecedesSpaFallback(config), "the general /api location must sit above the SPA fallback");
    }
}
