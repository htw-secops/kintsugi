using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Kintsugi.Application.UpdateDownloads.Commands.ReportUpdateDownloads;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.Tests.WebApi;

/// <summary>
/// Both halves of the agent-route checklist for <c>POST /api/update-downloads</c>: nginx demands a fleet
/// certificate on the path, and <c>[RequireAgentIdentity]</c> refuses a certificate whose CN is not the
/// host the report claims to be. Nothing else checks either.
/// </summary>
public class UpdateDownloadsRouteTests : IClassFixture<ControllerRouteGateTests.RouteTableFactory>
{
    private readonly ControllerRouteGateTests.RouteTableFactory _factory;

    public UpdateDownloadsRouteTests(ControllerRouteGateTests.RouteTableFactory factory) => _factory = factory;

    private static int? Run(string certificateCn, object command)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers[RequireAgentIdentityAttribute.CertificateCnHeader] = certificateCn;
        http.Request.Headers[RequireAgentIdentityAttribute.CertificateVerifiedHeader] = "SUCCESS";
        var context = new ActionExecutingContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()),
            new List<IFilterMetadata>(),
            new Dictionary<string, object?> { ["command"] = command },
            controller: new object());

        new RequireAgentIdentityAttribute().OnActionExecuting(context);
        return context.Result is null ? null : (context.Result as ObjectResult)?.StatusCode ?? -1;
    }

    [Fact]
    public void ReportWhoseBodySerialIsNotTheCertificatesCn_Is403()
    {
        var report = new ReportUpdateDownloadsCommand("SERIAL-1", Array.Empty<UpdateDownloadInput>());

        Assert.Equal(StatusCodes.Status403Forbidden, Run("SOMEONE-ELSE", report));
        Assert.Null(Run("SERIAL-1", report));
    }

    [Fact]
    public void TheRouteCarriesRequireAgentIdentity()
    {
        var endpoint = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText?.TrimStart('/') == "api/update-downloads"
                && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST") == true);

        Assert.NotNull(endpoint.Metadata.GetMetadata<RequireAgentIdentityAttribute>());
    }

    [Theory]
    [InlineData("/api/update-downloads")]
    [InlineData("/api/Update-Downloads/")]
    public void NginxRequiresAFleetCertificateOnTheRoute(string path)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Kintsugi.sln")))
        {
            directory = directory.Parent;
        }

        var config = File.ReadAllText(Path.Combine(directory!.FullName, "nginx", "default.conf"));
        var agentLocation = Regex.Match(config, @"location ~\* (\^/api/\(host\|[^ ]+) \{");
        Assert.True(agentLocation.Success, "the agent-certificate location was not found in nginx/default.conf");

        Assert.Matches(new Regex(agentLocation.Groups[1].Value, RegexOptions.IgnoreCase), path);
    }
}
