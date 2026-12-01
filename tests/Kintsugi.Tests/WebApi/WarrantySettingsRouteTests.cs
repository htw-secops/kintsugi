using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.Tests.WebApi;

/// <summary>
/// The route checklist for <c>/api/admin/warranty-settings</c>: it carries <c>[RequireAdminSession]</c> (the PUT
/// stores vendor secrets), it is never inside nginx's agent-certificate regex, and nginx proxies it through the
/// general <c>/api</c> location above the SPA fallback.
/// </summary>
public class WarrantySettingsRouteTests : IClassFixture<ControllerRouteGateTests.RouteTableFactory>
{
    private const string Pattern = "api/admin/warranty-settings";

    private readonly ControllerRouteGateTests.RouteTableFactory _factory;

    public WarrantySettingsRouteTests(ControllerRouteGateTests.RouteTableFactory factory) => _factory = factory;

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    public void TheRouteCarriesRequireAdminSession(string method)
    {
        var endpoint = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText?.TrimStart('/') == Pattern
                && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) == true);

        Assert.NotNull(endpoint.Metadata.GetMetadata<RequireAdminSessionAttribute>());
    }

    [Fact]
    public void NginxProxiesTheRoute_OutsideTheAgentRegex_AboveTheSpaFallback()
    {
        var config = NginxConfig.Read();

        Assert.DoesNotMatch(NginxConfig.AgentRegex(config), "/" + Pattern);
        Assert.True(NginxConfig.ApiLocationPrecedesSpaFallback(config), "the general /api location must sit above the SPA fallback");
    }
}
