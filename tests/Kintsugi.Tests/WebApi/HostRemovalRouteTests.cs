using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kintsugi.Tests.WebApi;

/// <summary>
/// <c>POST /api/integration/v1/host-removal</c> (IP-1257) against the real application: the four results, always as a 200
/// once the caller is accepted, and a real soft delete behind <c>removal_requested</c>. Who may call it, and that no other
/// list can, is in <see cref="IntegrationCallerRouteTests"/>. Its own class, so its own database: removing a host here must
/// not disturb the host that class reads back as healthy. Each test uses a serial of its own for the same reason.
/// </summary>
public class HostRemovalRouteTests : IClassFixture<IntegrationCallerRouteTests.Factory>
{
    private const string Path = "/api/integration/v1/host-removal";
    private readonly IntegrationCallerRouteTests.Factory _factory;

    public HostRemovalRouteTests(IntegrationCallerRouteTests.Factory factory) => _factory = factory;

    private async Task<HttpResponseMessage> Post(string body, string? token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", token ?? IntegrationCallerRouteTests.Factory.Token(email: IntegrationCallerRouteTests.RemovalCaller));
        return await _factory.CreateClient().SendAsync(request);
    }

    private void Seed(string serial, bool server = false, bool removed = false)
    {
        _ = _factory.CreateClient(); // builds the host, and with it the seed
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var host = new Kintsugi.Domain.Entities.Host("H-" + serial, serial);
        if (server)
        {
            host.RecordRole(true);
        }

        if (removed)
        {
            host.RequestRemoval();
        }

        db.Hosts.Add(host);
        db.SaveChanges();
    }

    private Kintsugi.Domain.Entities.Host Stored(string serial)
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Hosts.AsNoTracking().Single(h => h.SerialNumber == serial);
    }

    private static async Task<(string Serial, string Result)> Answer(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(2, body.RootElement.EnumerateObject().Count());
        return (body.RootElement.GetProperty("serial").GetString()!, body.RootElement.GetProperty("result").GetString()!);
    }

    [Fact]
    public async Task ALiveDevice_IsSoftDeleted_AndTheAnswerNamesTheNormalisedSerial()
    {
        Seed("RM-LIVE-1");

        Assert.Equal(("RM-LIVE-1", "removal_requested"), await Answer(await Post("""{"serial":"  rm-live-1 "}""")));

        var host = Stored("RM-LIVE-1");
        Assert.NotNull(host.DeletedAtUtc);
        Assert.True(host.RemovalRequested);
    }

    [Fact]
    public async Task ASecondCall_IsAlreadyRemoved()
    {
        Seed("RM-TWICE-1");
        Assert.Equal("removal_requested", (await Answer(await Post("""{"serial":"RM-TWICE-1"}"""))).Result);
        var removedAt = Stored("RM-TWICE-1").DeletedAtUtc;

        Assert.Equal(("RM-TWICE-1", "already_removed"), await Answer(await Post("""{"serial":"rm-twice-1"}""")));
        Assert.Equal(removedAt, Stored("RM-TWICE-1").DeletedAtUtc);
    }

    [Fact]
    public async Task ARowRemovedByAnAdministrator_IsAlreadyRemoved()
    {
        Seed("RM-GONE-1", removed: true);

        Assert.Equal(("RM-GONE-1", "already_removed"), await Answer(await Post("""{"serial":"RM-GONE-1"}""")));
    }

    [Fact]
    public async Task NoRow_IsA200NotFound_NotA404()
    {
        Assert.Equal(("RM-NOBODY-1", "not_found"), await Answer(await Post("""{"serial":"rm-nobody-1"}""")));
    }

    [Fact]
    public async Task AServer_IsRefused_AndLeftAlone()
    {
        Seed("RM-SERVER-1", server: true);

        Assert.Equal(("RM-SERVER-1", "server_refused"), await Answer(await Post("""{"serial":"RM-SERVER-1"}""")));

        var host = Stored("RM-SERVER-1");
        Assert.Null(host.DeletedAtUtc);
        Assert.False(host.RemovalRequested);
        Assert.Equal(HostRole.Server, host.Role);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"serial":null}""")]
    [InlineData("""{"serial":""}""")]
    [InlineData("""{"serial":"   "}""")]
    public async Task AnEmptySerial_Is400(string body)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(body)).StatusCode);
    }

    [Fact]
    public async Task ASerialOverOneHundredCharacters_Is400()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Post($$"""{"serial":"{{new string('A', 101)}}"}""")).StatusCode);
    }

    [Fact]
    public async Task AnUnlistedCaller_IsRefusedBeforeAnythingIsLookedAt_EvenWithABadBody()
    {
        Seed("RM-REFUSED-1");

        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("""{"serial":"RM-REFUSED-1"}""", IntegrationCallerRouteTests.Factory.Token())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("{}", IntegrationCallerRouteTests.Factory.Token())).StatusCode);
        Assert.Null(Stored("RM-REFUSED-1").DeletedAtUtc);
    }
}
