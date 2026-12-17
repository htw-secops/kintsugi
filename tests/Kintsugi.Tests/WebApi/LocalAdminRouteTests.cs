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
using Kintsugi.Application.Laps;
using Kintsugi.WebApi.Controllers;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.Tests.WebApi;

/// <summary>
/// Both gates of the local-administrator routes (IP-1272): the two agent routes need nginx's fleet certificate and a CN
/// matching the body's serial, and every admin route needs an admin session. Plus the reveal's name coming from the session
/// and its response never being cached.
/// </summary>
public class LocalAdminRouteTests : IClassFixture<ControllerRouteGateTests.RouteTableFactory>
{
    private readonly ControllerRouteGateTests.RouteTableFactory _factory;

    public LocalAdminRouteTests(ControllerRouteGateTests.RouteTableFactory factory) => _factory = factory;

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
    public void ABodyWhoseSerialIsNotTheCertificatesCn_Is403_OnBothAgentRoutes()
    {
        var report = new ReportLocalAdminCommand("SERIAL-1", true, "ok", "ith-admin", null, "logon", "local-ok", [], [], [], null, null);
        var escrow = new EscrowLocalAdminPasswordCommand("SERIAL-1", Guid.NewGuid(), "ith-admin", "projects/p/locations/l/keyRings/r/cryptoKeys/k/cryptoKeyVersions/1", "AAAA");

        foreach (var command in new object[] { report, escrow })
        {
            Assert.Equal(StatusCodes.Status403Forbidden, Run("SOMEONE-ELSE", command));
            Assert.Null(Run("SERIAL-1", command));
        }
    }

    [Fact]
    public void TheAgentRoutesCarryRequireAgentIdentity_AndTheAdminRoutesRequireAnAdminSession()
    {
        Assert.NotNull(Endpoint("POST", "api/local-admin").Metadata.GetMetadata<RequireAgentIdentityAttribute>());
        Assert.NotNull(Endpoint("POST", "api/local-admin-escrow").Metadata.GetMetadata<RequireAgentIdentityAttribute>());
        foreach (var (method, pattern) in new[]
                 {
                     ("GET", "api/admin/local-admin"),
                     ("GET", "api/admin/local-admin/host/{hostId:guid}"),
                     ("GET", "api/admin/local-admin/settings"),
                     ("PUT", "api/admin/local-admin/settings"),
                     ("POST", "api/admin/local-admin/{hostId:guid}/rotate"),
                     ("GET", "api/admin/local-admin/passwords"),
                     ("POST", "api/admin/local-admin/passwords/{passwordId:guid}/reveal"),
                 })
        {
            Assert.NotNull(Endpoint(method, pattern).Metadata.GetMetadata<RequireAdminSessionAttribute>());
        }
    }

    [Theory]
    [InlineData("/api/local-admin", true)]
    [InlineData("/api/Local-Admin/", true)]
    [InlineData("/api/local-admin-escrow", true)]
    [InlineData("/api/admin/local-admin", false)]
    [InlineData("/api/admin/local-admin/settings", false)]
    public void NginxRequiresAFleetCertificateOnTheAgentRoutesAlone(string path, bool gated)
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

    private static LocalAdminController ControllerFor(Mock<ISender> sender) => new(sender.Object, NullLogger<LocalAdminController>.Instance)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Email, "admin@example.com")], "test")),
            },
        },
    };

    [Fact]
    public async Task TheRevealTakesTheNameFromTheSession_AndForbidsCaching()
    {
        RevealLocalAdminPasswordCommand? sent = null;
        var hostId = Guid.NewGuid();
        var sender = new Mock<ISender>();
        sender.Setup(s => s.Send(It.IsAny<RevealLocalAdminPasswordCommand>(), It.IsAny<CancellationToken>()))
            .Callback((IRequest<RevealedLocalAdminPasswordDto> c, CancellationToken _) => sent = (RevealLocalAdminPasswordCommand)c)
            .ReturnsAsync(new RevealedLocalAdminPasswordDto("fake-password", "ith-admin", "SERIAL-1", Guid.NewGuid(), DateTimeOffset.UtcNow, true));
        var controller = ControllerFor(sender);

        await controller.Reveal(hostId, new RevealLocalAdminPasswordRequest("Locked out"), CancellationToken.None);

        Assert.NotNull(sent);
        Assert.Equal(hostId, sent!.PasswordId);
        Assert.Equal("Locked out", sent.Reason);
        Assert.Equal(AdminRemoteControlController.DescribeRequester(controller.User), sent.Actor);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        // The body has nowhere to put a name.
        Assert.Equal(["Reason"], typeof(RevealLocalAdminPasswordRequest).GetProperties().Select(p => p.Name));
        Assert.DoesNotContain("Actor", typeof(UpdateLapsSettingsRequest).GetProperties().Select(p => p.Name));
    }

    [Fact]
    public async Task TheSettingsSaveAndRotateTakeTheNameFromTheSession()
    {
        UpdateLapsSettingsCommand? saved = null;
        RequestLocalAdminRotationCommand? rotated = null;
        var sender = new Mock<ISender>();
        sender.Setup(s => s.Send(It.IsAny<UpdateLapsSettingsCommand>(), It.IsAny<CancellationToken>()))
            .Callback((IRequest<LapsSettingsDto> c, CancellationToken _) => saved = (UpdateLapsSettingsCommand)c)
            .ReturnsAsync(LapsSettingsDto.From(Kintsugi.Domain.Entities.LapsSettings.Defaults()));
        sender.Setup(s => s.Send(It.IsAny<RequestLocalAdminRotationCommand>(), It.IsAny<CancellationToken>()))
            .Callback((IRequest c, CancellationToken _) => rotated = (RequestLocalAdminRotationCommand)c)
            .Returns(Task.CompletedTask);
        var controller = ControllerFor(sender);

        await controller.PutSettings(new UpdateLapsSettingsRequest(Kintsugi.Domain.Enums.LapsMode.Off, null, null, null, false, 30, 24, null), CancellationToken.None);
        await controller.Rotate(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(AdminRemoteControlController.DescribeRequester(controller.User), saved!.UpdatedBy);
        Assert.Equal(AdminRemoteControlController.DescribeRequester(controller.User), rotated!.Actor);
    }
}
