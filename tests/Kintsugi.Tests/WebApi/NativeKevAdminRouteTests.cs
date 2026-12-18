using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.Tests.WebApi;

public class NativeKevAdminRouteTests(ControllerRouteGateTests.RouteTableFactory factory)
    : IClassFixture<ControllerRouteGateTests.RouteTableFactory>
{
    [Theory]
    [InlineData("kev-backlog")]
    [InlineData("exposure-report")]
    [InlineData("exposure-report.csv")]
    public void NativePolicyNeedsTheNewAdminClientAndSession(string path)
    {
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>().Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
            .ToList();
        var route = Assert.Single(routes, r => r.RoutePattern.RawText?.TrimStart('/') == $"api/admin/autonomy/v2/{path}");
        Assert.NotNull(route.Metadata.GetMetadata<RequireAdminSessionAttribute>());
        Assert.DoesNotContain(routes, r => r.RoutePattern.RawText?.TrimStart('/') == $"api/admin/autonomy/{path}");
    }
}
