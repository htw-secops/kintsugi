using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.WebApi.Filters;

namespace Kintsugi.Tests.WebApi;

/// <summary>
/// The route checklist for <c>/api/admin/server-patching</c> (IP-1130), against the real application: no session is refused
/// once sign-in is on, an end-user device is refused, and nginx proxies the route outside the agent regex, above the SPA
/// fallback. Do now restarts a server, so an anonymous caller here could restart one at will.
/// </summary>
public class ServerPatchingRouteTests :
    IClassFixture<ServerPatchingRouteTests.SignInOn>, IClassFixture<ServerPatchingRouteTests.SignInOff>, IClassFixture<ControllerRouteGateTests.RouteTableFactory>
{
    private readonly SignInOn _signInOn;
    private readonly SignInOff _signInOff;
    private readonly ControllerRouteGateTests.RouteTableFactory _routes;

    public ServerPatchingRouteTests(SignInOn signInOn, SignInOff signInOff, ControllerRouteGateTests.RouteTableFactory routes)
    {
        _signInOn = signInOn;
        _signInOff = signInOff;
        _routes = routes;
    }

    private static object Window => new { mode = "Window", window = new { day = "Sunday", start = "22:00", hours = 2, timeZone = "Australia/Sydney" } };

    [Theory]
    [InlineData("PUT", "api/admin/server-patching/{hostId:guid}/mode")]
    [InlineData("POST", "api/admin/server-patching/{hostId:guid}/do-now")]
    public void BothRoutesCarryRequireAdminSession(string method, string pattern)
    {
        var endpoint = _routes.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText?.TrimStart('/') == pattern
                && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) == true);

        Assert.NotNull(endpoint.Metadata.GetMetadata<RequireAdminSessionAttribute>());
    }

    [Fact]
    public void NginxProxiesTheRoute_OutsideTheAgentRegex_AboveTheSpaFallback()
    {
        var config = NginxConfig.Read();

        Assert.DoesNotMatch(NginxConfig.AgentRegex(config), $"/api/admin/server-patching/{Guid.NewGuid()}/do-now");
        Assert.DoesNotMatch(NginxConfig.AgentRegex(config), $"/api/admin/server-patching/{Guid.NewGuid()}/mode");
        Assert.True(NginxConfig.ApiLocationPrecedesSpaFallback(config), "the general /api location must sit above the SPA fallback");
    }

    [Fact]
    public async Task NoSession_IsRefused_AndChangesNothing()
    {
        var client = _signInOn.CreateClient();

        var mode = await client.PutAsJsonAsync($"/api/admin/server-patching/{_signInOn.ServerId}/mode", Window);
        var doNow = await client.PostAsync($"/api/admin/server-patching/{_signInOn.ServerId}/do-now", null);

        Assert.Contains(mode.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        Assert.Contains(doNow.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        var server = _signInOn.Read(_signInOn.ServerId);
        Assert.Equal(ServerPatchMode.Manual, server.PatchMode);
        Assert.Null(server.PatchRunRequestedUtc);
    }

    [Fact]
    public async Task AnEndUserDevice_IsRefused()
    {
        var client = _signInOff.CreateClient();

        var mode = await client.PutAsJsonAsync($"/api/admin/server-patching/{_signInOff.LaptopId}/mode", new { mode = "Anytime" });
        var doNow = await client.PostAsync($"/api/admin/server-patching/{_signInOff.LaptopId}/do-now", null);

        Assert.Equal(HttpStatusCode.BadRequest, mode.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, doNow.StatusCode);
        Assert.Null(_signInOff.Read(_signInOff.LaptopId).PatchRunRequestedUtc);
    }

    [Fact]
    public async Task AServer_TakesAWindowAndDoNow()
    {
        var client = _signInOff.CreateClient();

        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/admin/server-patching/{_signInOff.ServerId}/mode", Window)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/admin/server-patching/{_signInOff.ServerId}/do-now", null)).StatusCode);

        var server = _signInOff.Read(_signInOff.ServerId);
        Assert.Equal(ServerPatchMode.Window, server.PatchMode);
        Assert.Equal("Australia/Sydney", server.PatchWindowTimeZone);
        Assert.True(server.PatchRunPending);
    }

    /// <summary>Sign-in on, with one administrator listed: a request with no session is refused.</summary>
    public sealed class SignInOn : Factory
    {
        public SignInOn() : base(signInOn: true) { }
    }

    /// <summary>Sign-in not set up yet, the posture <see cref="RequireAdminSessionAttribute"/> lets through, so the
    /// request reaches the handler and the device's role decides.</summary>
    public sealed class SignInOff : Factory
    {
        public SignInOff() : base(signInOn: false) { }
    }

    public abstract class Factory : WebApplicationFactory<Program>
    {
        private readonly bool _signInOn;
        private readonly string _keyRing = Path.Combine(Path.GetTempPath(), "kintsugi-server-patching-" + Guid.NewGuid().ToString("N"));
        private readonly string _database = "server-patching-" + Guid.NewGuid().ToString("N");
        private bool _seeded;

        protected Factory(bool signInOn) => _signInOn = signInOn;

        public Guid ServerId { get; private set; }
        public Guid LaptopId { get; private set; }

        public Kintsugi.Domain.Entities.Host Read(Guid id)
        {
            using var scope = Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Hosts.AsNoTracking().Single(h => h.Id == id);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Database", "Host=unused;Database=unused");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
                // EF Core 9+ keeps each AddDbContext's configure action as its own service and replays it when the options
                // are built, so removing the options alone still leaves UseNpgsql applied beside UseInMemoryDatabase.
                services.RemoveAll<IDbContextOptionsConfiguration<ApplicationDbContext>>();
                services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(_database));
                services.Configure<KeyManagementOptions>(options =>
                    options.XmlRepository = new FileSystemXmlRepository(Directory.CreateDirectory(_keyRing), NullLoggerFactory.Instance));
                foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)).ToList())
                {
                    services.Remove(hosted);
                }
            });
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = base.CreateHost(builder);
            if (!_seeded)
            {
                using var scope = host.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                if (_signInOn)
                {
                    db.AuthenticationSettings.Add(
                        AuthenticationSettings.Create(AuthProvider.GoogleWorkspace, "client-id", "secret", null, null, null, true, ["admin@example.com"]));
                }

                var server = new Kintsugi.Domain.Entities.Host("SRV-1", "SERIAL-SRV", "Windows Server 2022");
                server.RecordRole(isServer: true);
                var laptop = new Kintsugi.Domain.Entities.Host("PC-1", "SERIAL-PC", "Windows 11 Pro");
                db.Hosts.AddRange(server, laptop);
                db.SaveChanges();
                ServerId = server.Id;
                LaptopId = laptop.Id;
                _seeded = true;
            }

            return host;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(_keyRing))
            {
                Directory.Delete(_keyRing, recursive: true);
            }
        }
    }
}
