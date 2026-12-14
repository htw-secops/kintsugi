using System.Security.Claims;
using System.Text.RegularExpressions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Kintsugi.Application.BitLockerKeys.Commands.ReportBitLockerKeys;
using Kintsugi.Application.BitLockerKeys.Commands.RevealBitLockerKey;
using Kintsugi.WebApi.Controllers;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.Tests.WebApi;

/// <summary>
/// Both gates of the BitLocker routes (IP-1158): the agent route needs nginx's fleet certificate and a CN matching the
/// body's serial, and every admin route needs an admin session. Plus the reveal's name coming from the session.
/// </summary>
public class BitLockerKeysRouteTests : IClassFixture<ControllerRouteGateTests.RouteTableFactory>
{
    private const string Id = "{11111111-2222-3333-4444-555555555555}";
    private readonly ControllerRouteGateTests.RouteTableFactory _factory;

    public BitLockerKeysRouteTests(ControllerRouteGateTests.RouteTableFactory factory) => _factory = factory;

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

    private RouteEndpoint Endpoint(string method, string pattern) => _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
        .OfType<RouteEndpoint>()
        .Single(e => e.RoutePattern.RawText?.TrimStart('/') == pattern
            && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) == true);

    [Fact]
    public void AReportWhoseSerialIsNotTheCertificatesCn_Is403()
    {
        var report = new ReportBitLockerKeysCommand("SERIAL-1", "C:", [new(Id)]);

        Assert.Equal(StatusCodes.Status403Forbidden, Run("SOMEONE-ELSE", report));
        Assert.Null(Run("SERIAL-1", report));
    }

    [Fact]
    public void TheAgentRouteCarriesRequireAgentIdentity_AndTheAdminRoutesRequireAnAdminSession()
    {
        Assert.NotNull(Endpoint("POST", "api/bitlocker-keys").Metadata.GetMetadata<RequireAgentIdentityAttribute>());
        foreach (var (method, pattern) in new[]
                 {
                     ("GET", "api/admin/bitlocker-keys"),
                     ("GET", "api/admin/bitlocker-keys/host/{hostId:guid}"),
                     ("POST", "api/admin/bitlocker-keys/{id:guid}/reveal"),
                 })
        {
            Assert.NotNull(Endpoint(method, pattern).Metadata.GetMetadata<RequireAdminSessionAttribute>());
        }
    }

    [Theory]
    [InlineData("/api/bitlocker-keys", true)]
    [InlineData("/api/BitLocker-Keys/", true)]
    [InlineData("/api/admin/bitlocker-keys", false)]
    public void NginxRequiresAFleetCertificateOnTheAgentRouteAlone(string path, bool gated)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Kintsugi.sln")))
        {
            directory = directory.Parent;
        }

        var config = File.ReadAllText(Path.Combine(directory!.FullName, "nginx", "default.conf"));
        var agentLocation = Regex.Match(config, @"location ~\* (\^/api/\(host\|[^ ]+) \{");
        Assert.True(agentLocation.Success, "the agent-certificate location was not found in nginx/default.conf");

        Assert.Equal(gated, new Regex(agentLocation.Groups[1].Value, RegexOptions.IgnoreCase).IsMatch(path));
    }

    [Fact]
    public async Task TheRevealTakesTheNameFromTheSession_AndForbidsCaching()
    {
        RevealBitLockerKeyCommand? sent = null;
        var sender = new Mock<ISender>();
        sender.Setup(s => s.Send(It.IsAny<RevealBitLockerKeyCommand>(), It.IsAny<CancellationToken>()))
            .Callback((IRequest<RevealedBitLockerKeyDto> c, CancellationToken _) => sent = (RevealBitLockerKeyCommand)c)
            .ReturnsAsync(new RevealedBitLockerKeyDto(Guid.NewGuid(), Id, "111111-222222-333333-444444-555555-666666-777777-888888"));
        var controller = new BitLockerKeysController(sender.Object, NullLogger<BitLockerKeysController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Email, "admin@example.com")], "test")),
                },
            },
        };

        await controller.Reveal(Guid.NewGuid(), new RevealBitLockerKeyRequest("Recovery screen"), CancellationToken.None);

        Assert.NotNull(sent);
        Assert.Equal("Recovery screen", sent!.Reason);
        Assert.Equal(AdminRemoteControlController.DescribeRequester(controller.User), sent.Actor);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        // The body has nowhere to put a name.
        Assert.Equal(["Reason"], typeof(RevealBitLockerKeyRequest).GetProperties().Select(p => p.Name));
    }
}
