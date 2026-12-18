using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.WebApi.Filters;
using Kintsugi.WebApi.Security;

namespace Kintsugi.Tests.WebApi;

/// <summary>
/// The integration caller (IP-1011), against the real application: a Google-style ID token is accepted on
/// <c>/api/integration/v1/host-health</c> only for the saved audience, a verified email and a listed caller — and the
/// same good token opens nothing else, admin, agent, script or remote control alike. Tokens are minted with a local key
/// that the test's <see cref="GoogleIdTokenVerifier"/> trusts in place of Google's published ones; everything else is
/// the production verifier and filter.
/// </summary>
public class IntegrationCallerRouteTests : IClassFixture<IntegrationCallerRouteTests.Factory>
{
    public const string Audience = "https://kintsugi.example.com/api/integration/v1/host-health";
    public const string Caller = "register-reader@project.iam.gserviceaccount.com";
    public const string HorizonCaller = "horizon-reader@project.iam.gserviceaccount.com";
    private const string Path = "/api/integration/v1/host-health";
    private const string HorizonPath = "/api/integration/v1/horizon-compliance";
    private const string KevPath = "/api/integration/v1/kev-findings";
    private const string VendorAlertsPath = "/api/integration/v1/vendor-cve-alerts";
    public const string KevCaller = "kev-reader@project.iam.gserviceaccount.com";
    public const string RemovalCaller = "decommission@project.iam.gserviceaccount.com";
    private const string RemovalPath = "/api/integration/v1/host-removal";

    private readonly Factory _factory;

    public IntegrationCallerRouteTests(Factory factory) => _factory = factory;

    private async Task<HttpResponseMessage> Get(string path, string? token, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (request.Method != HttpMethod.Get)
        {
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        }

        return await _factory.CreateClient().SendAsync(request);
    }

    [Fact]
    public async Task TheRightAudience_AVerifiedEmail_AndAListedCaller_ReadHostHealth()
    {
        var response = await Get(Path, Factory.Token());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var host = body.RootElement.GetProperty("hosts").EnumerateArray().Single();
        Assert.Equal("5CG4123ABC", host.GetProperty("serial").GetString());
        Assert.Equal("active", host.GetProperty("agent_state").GetString());
        Assert.Equal("on", host.GetProperty("disk_encryption").GetString());
        Assert.EndsWith("/hosts?search=5CG4123ABC", host.GetProperty("host_url").GetString());
        Assert.True(body.RootElement.TryGetProperty("generated_at", out _));
        // Less than the Hosts list, on purpose: no inventory, no person.
        Assert.False(host.TryGetProperty("assignedShortName", out _));
        Assert.False(host.TryGetProperty("location", out _));
    }

    [Fact]
    public async Task AKevCaller_GetsOnlyTheCommittedNativeGeneration()
    {
        var response = await Get(KevPath, Factory.Token(email: KevCaller));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("kintsugi", body.RootElement.GetProperty("source").GetString());
        Assert.Equal(Factory.Now, body.RootElement.GetProperty("generated_at").GetDateTimeOffset());
        Assert.Equal(Factory.Now, body.RootElement.GetProperty("synced_at").GetDateTimeOffset());
        var only = Assert.Single(body.RootElement.GetProperty("findings").EnumerateArray());
        Assert.Equal("kintsugi", only.GetProperty("source").GetString());
        Assert.True(body.RootElement.GetProperty("valid_until").GetDateTimeOffset() >
                    body.RootElement.GetProperty("synced_at").GetDateTimeOffset());
        Assert.True(body.RootElement.GetProperty("source_ok").GetBoolean());
        Assert.True(body.RootElement.GetProperty("partial").GetBoolean());
        Assert.Equal(KevCoverage.Version, body.RootElement.GetProperty("assessment_version").GetString());
        Assert.Equal(1, body.RootElement.GetProperty("coverage").GetProperty("pending_devices").GetInt32());
    }

    [Fact]
    public async Task AKevCaller_GetsNativeDetectionTimeAndProduct()
    {
        var response = await Get(KevPath, Factory.Token(email: KevCaller));

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var own = body.RootElement.GetProperty("findings").EnumerateArray().Single(f => f.GetProperty("source").GetString() == "kintsugi");
        Assert.Equal("5CG4123ABC", own.GetProperty("serial").GetString());
        Assert.Equal("PC-1", own.GetProperty("hostname").GetString());
        Assert.Equal("CVE-2099-0001", own.GetProperty("cve").GetString());
        Assert.Equal("open", own.GetProperty("state").GetString());
        // The age is the day Kintsugi first saw it, and what it cannot know is null, never made up.
        Assert.Equal(Factory.OwnFirstSeen, own.GetProperty("found_at").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, own.GetProperty("exprt_rating").ValueKind);
        Assert.Equal("Native product", own.GetProperty("product").GetString());
        Assert.Equal("2.0", own.GetProperty("installed_version").GetString());
        Assert.Equal("2026-11-22", own.GetProperty("kev_due_date").GetString());
        Assert.False(own.GetProperty("mismatch").GetBoolean());
    }

    [Fact]
    public async Task EachRouteHasItsOwnCallerList()
    {
        // A host-health caller is not a KEV caller, and the other way round.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(KevPath, Factory.Token())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(Path, Factory.Token(email: KevCaller))).StatusCode);
    }

    /// <summary>The removal route changes data, so it is the one that must stay shut to every other list, and the others to it.
    /// Each refusal is checked with a body that would otherwise remove a host.</summary>
    [Fact]
    public async Task TheRemovalList_IsSeparateFromEveryOther_BothWays()
    {
        async Task<HttpStatusCode> Remove(string email)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, RemovalPath)
            {
                Content = new StringContent("{\"serial\":\"5CG4123ABC\"}", System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Factory.Token(email: email));
            return (await _factory.CreateClient().SendAsync(request)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await Remove(Caller));
        Assert.Equal(HttpStatusCode.Unauthorized, await Remove(HorizonCaller));
        Assert.Equal(HttpStatusCode.Unauthorized, await Remove(KevCaller));
        // ...and a removal caller gains none of the reads.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(Path, Factory.Token(email: RemovalCaller))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(HorizonPath, Factory.Token(email: RemovalCaller))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(KevPath, Factory.Token(email: RemovalCaller))).StatusCode);
    }

    [Theory]
    [InlineData("no token", null)]
    [InlineData("garbage", "not-a-token")]
    public async Task TheKevRoute_RefusesWithABare401(string why, string? token)
    {
        var response = await Get(KevPath, token);

        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, why);
    }

    public static IEnumerable<object?[]> Refused() =>
    [
        ["no token", null],
        ["a wrong audience", Factory.Token(audience: "https://somewhere-else.example.com/")],
        ["an unverified email", Factory.Token(emailVerified: false)],
        ["an unlisted email", Factory.Token(email: "someone-else@project.iam.gserviceaccount.com")],
        ["a wrong issuer", Factory.Token(issuer: "https://issuer.example.com")],
        ["an expired token", Factory.Token(expires: DateTime.UtcNow.AddMinutes(-10))],
        ["another key's signature", Factory.Token(key: new RsaSecurityKey(RSA.Create(2048)) { KeyId = "other" })],
        ["garbage", "not-a-token"],
    ];

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task EverythingElse_IsABare401(string why, string? token)
    {
        var response = await Get(Path, token);

        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, why);
        // MVC's generic "Unauthorized" problem body at most: never which check failed, which would tell a prober
        // how far its token got.
        var body = await response.Content.ReadAsStringAsync();
        foreach (var word in new[] { "audience", "email", "caller", "verif", "issuer", "expire", "configured" })
        {
            Assert.DoesNotContain(word, body, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>One route of each kind the caller must never reach. Each refuses the good token: it is checked only
    /// by <see cref="RequireIntegrationCallerAttribute"/>, never turned into a signed-in user or an agent identity.</summary>
    [Theory]
    [InlineData("GET", "/api/hosts")]
    [InlineData("GET", "/api/admin/asset-register")]
    [InlineData("PUT", "/api/admin/asset-register")]
    [InlineData("POST", "/api/admin/asset-register/pull")]
    [InlineData("GET", "/api/admin/settings/authentication")]
    [InlineData("POST", "/api/upgrade-paths/sign-script")]
    [InlineData("POST", "/api/upgrade-paths/save")]
    [InlineData("POST", "/api/admin/software")]
    [InlineData("DELETE", "/api/hosts/00000000-0000-0000-0000-000000000001")]
    [InlineData("POST", "/api/admin/remote-control/sessions")]
    [InlineData("POST", "/api/agent-packages")]
    [InlineData("POST", "/api/host")]
    [InlineData("GET", "/api/upgrade-paths?serialNumber=5CG4123ABC")]
    [InlineData("GET", "/api/baseline?serialNumber=5CG4123ABC")]
    public async Task TheGoodToken_OpensNoOtherRoute(string method, string path)
    {
        var response = await Get(path, Factory.Token(), new HttpMethod(method));

        // A refusal of some kind — 401/403 from the gate, or 400 where MVC's model validation answers a POST before
        // the gate runs. Never a success, and never a 404 (every path here is real, so a typo cannot pass vacuously).
        Assert.True(
            (int)response.StatusCode is >= 400 and < 500 && response.StatusCode != HttpStatusCode.NotFound,
            $"{method} {path} answered {(int)response.StatusCode} to an integration caller");
    }

    [Theory]
    [InlineData("/api/hosts")]
    [InlineData("/api/admin/asset-register")]
    [InlineData("/api/admin/settings/authentication")]
    public async Task TheGoodToken_IsNotASignedInAdministrator(string path)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(path, Factory.Token())).StatusCode);
    }

    [Fact]
    public async Task TheHorizonFeed_AnswersAListedCaller_WithTheDocumentedFields()
    {
        var response = await Get(HorizonPath, Factory.Token(email: HorizonCaller));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var row = body.RootElement.EnumerateArray().Single();
        Assert.Equal("PC-1", row.GetProperty("hostname").GetString());
        Assert.Equal("5CG4123ABC", row.GetProperty("serial").GetString()!.Trim().ToUpperInvariant());
        Assert.True(row.TryGetProperty("build", out _));
        Assert.True(row.TryGetProperty("compliance_status", out _));
        Assert.True(row.TryGetProperty("reboot_required", out _));
        Assert.NotEqual(JsonValueKind.Null, row.GetProperty("last_seen").ValueKind);
    }

    [Fact]
    public async Task FleetSummary_UsesOnlyTheHorizonCallerList_AndReturnsNoHostIdentifiers()
    {
        const string route = "/api/integration/v1/horizon-fleet";
        var response = await Get(route, Factory.Token(email: HorizonCaller));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(json);
        Assert.Equal("kintsugi-fleet-v1", body.RootElement.GetProperty("basis").GetString());
        Assert.Equal(1, body.RootElement.GetProperty("managed_devices").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("register").ValueKind);
        Assert.DoesNotContain("PC-1", json);
        Assert.DoesNotContain("5CG4123ABC", json);
        foreach (var token in new string?[] { null, Factory.Token(), Factory.Token(email: KevCaller), Factory.Token(email: RemovalCaller) })
            Assert.Equal(HttpStatusCode.Unauthorized, (await Get(route, token)).StatusCode);
    }

    [Fact]
    public async Task TheVendorAlerts_AnswerHorizonsCaller_WithTheDocumentedFields_AndNoOtherCaller()
    {
        var response = await Get(VendorAlertsPath + "?since=2000-01-01T00:00:00Z", Factory.Token(email: HorizonCaller));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var alert = body.RootElement.GetProperty("alerts").EnumerateArray().Single();
        Assert.Equal("CVE-2099-0001", alert.GetProperty("cve").GetString());
        Assert.Equal("Example Vendor Inc.", alert.GetProperty("vendor").GetString());
        Assert.Equal("examplevendorinc", alert.GetProperty("vendor_key").GetString());
        Assert.Equal("Example App", alert.GetProperty("product").GetString());
        Assert.False(alert.GetProperty("affects_fleet").GetBoolean());
        Assert.Equal("normal", alert.GetProperty("priority").GetString());
        Assert.Equal(JsonValueKind.Null, alert.GetProperty("exprt_rating").ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(alert.GetProperty("priority_reason").GetString()));
        Assert.Empty(alert.GetProperty("fleet_sources").EnumerateArray());
        Assert.True(body.RootElement.TryGetProperty("generated_at", out _));

        // Its own list is Horizon's, and nobody else's: not the host-health reader, not the KEV findings reader.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(VendorAlertsPath, Factory.Token())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(VendorAlertsPath, Factory.Token(email: KevCaller))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Get(VendorAlertsPath + "?since=not-a-date", Factory.Token(email: HorizonCaller))).StatusCode);
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task TheHorizonFeed_RefusesEverythingElse_WithABare401(string why, string? token)
    {
        Assert.True((await Get(HorizonPath, token)).StatusCode == HttpStatusCode.Unauthorized, why);
    }

    [Fact]
    public async Task EachFeed_RefusesTheOtherFeedsCaller()
    {
        // Being on one list never opens the other route: Horizon's account cannot read host health, and the host-health
        // reader cannot read the compliance feed.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(Path, Factory.Token(email: HorizonCaller))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(HorizonPath, Factory.Token())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(KevPath, Factory.Token(email: HorizonCaller))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(HorizonPath, Factory.Token(email: KevCaller))).StatusCode);
    }

    [Fact]
    public async Task TheHorizonFeed_IsStillAdminOnly_OnItsAdminRoute()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/admin/horizon/compliance", Factory.Token())).StatusCode);
    }

    [Fact]
    public void OnlyTheIntegrationRoutes_CarryTheAttribute_AndAreRateLimited()
    {
        var endpoints = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<RequireIntegrationCallerAttribute>() is not null)
            .ToList();

        Assert.Equal(
            ["api/integration/v1/horizon-compliance", "api/integration/v1/horizon-fleet", "api/integration/v1/host-health", "api/integration/v1/host-removal", "api/integration/v1/kev-findings", "api/integration/v1/vendor-cve-alerts"],
            endpoints.Select(e => e.RoutePattern.RawText!).Order().ToArray());
        foreach (var only in endpoints)
        {
            // Reads are GET; host removal is the one that changes anything, and is POST.
            Assert.Equal([only.RoutePattern.RawText!.EndsWith("host-removal") ? "POST" : "GET"], only.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);
            Assert.Equal(IntegrationRateLimit.PolicyName, only.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName);
            Assert.Null(only.Metadata.GetMetadata<RequireAdminSessionAttribute>());
        }
    }

    [Theory]
    [InlineData("host-health")]
    [InlineData("horizon-compliance")]
    [InlineData("horizon-fleet")]
    [InlineData("kev-findings")]
    [InlineData("vendor-cve-alerts")]
    [InlineData("host-removal")]
    public void Nginx_GivesTheRouteItsOwnExactGetOnlyLocation_DroppingCookies_And404sTheRest(string route)
    {
        var config = NginxConfig.Read();
        var start = config.IndexOf($"location = /api/integration/v1/{route} {{", StringComparison.Ordinal);
        Assert.True(start >= 0, "the route needs its own = location in nginx/default.conf");
        var block = config[start..config.IndexOf("\n    }\n", start, StringComparison.Ordinal)];

        Assert.Contains(route == "host-removal" ? "limit_except POST" : "limit_except GET", block);
        Assert.Contains("proxy_set_header Cookie \"\";", block);
        Assert.Contains("proxy_set_header X-Agent-Cert-Cn \"\";", block);
        Assert.Contains("proxy_set_header X-Agent-Cert-Verified \"\";", block);
        Assert.Contains("location ~* ^/api/integration(/|$) {\n        return 404;", config);
        Assert.DoesNotMatch(NginxConfig.AgentRegex(config), "/api/integration/v1/" + route);
        Assert.True(start < config.LastIndexOf("location / {", StringComparison.Ordinal), "above the SPA fallback");
    }

    /// <summary>The real application with an in-memory database holding: sign-in enabled (so admin routes are
    /// actually gated), the asset register settings naming <see cref="Audience"/> and <see cref="Caller"/>, and one
    /// host. Shaped like <c>ControllerRouteGateTests.RouteTableFactory</c>.</summary>
    public sealed class Factory : WebApplicationFactory<Program>
    {
        public static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        private sealed class TestClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private static readonly RsaSecurityKey Key = new(RSA.Create(2048)) { KeyId = "test-key" };

        private readonly string _keyRing = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kintsugi-integration-" + Guid.NewGuid().ToString("N"));
        private readonly string _database = "integration-caller-" + Guid.NewGuid().ToString("N");
        private bool _seeded;

        public static string Token(
            string audience = Audience,
            string email = Caller,
            bool emailVerified = true,
            string issuer = GoogleIdTokenVerifier.Issuer,
            DateTime? expires = null,
            SecurityKey? key = null) =>
            new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = issuer,
                Audience = audience,
                Claims = new Dictionary<string, object> { ["email"] = email, ["email_verified"] = emailVerified },
                NotBefore = (expires ?? DateTime.UtcNow.AddMinutes(30)).AddMinutes(-60),
                IssuedAt = (expires ?? DateTime.UtcNow.AddMinutes(30)).AddMinutes(-60),
                Expires = expires ?? DateTime.UtcNow.AddMinutes(30),
                SigningCredentials = new SigningCredentials(key ?? Key, SecurityAlgorithms.RsaSha256),
            });

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Database", "Host=unused;Database=unused");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new TestClock());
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

                var keys = new OpenIdConnectConfiguration();
                keys.SigningKeys.Add(Key);
                services.RemoveAll<IIdTokenVerifier>();
                services.AddSingleton<IIdTokenVerifier>(new GoogleIdTokenVerifier(new StaticConfigurationManager<OpenIdConnectConfiguration>(keys)));
            });
        }

        public static readonly DateTimeOffset OwnFirstSeen = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = base.CreateHost(builder);
            if (!_seeded)
            {
                using var scope = host.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                db.AuthenticationSettings.Add(
                    AuthenticationSettings.Create(AuthProvider.GoogleWorkspace, "client-id", "secret", null, null, null, true, ["admin@example.com"]));
                db.AssetRegisterSettings.Add(AssetRegisterSettings.Create(false, null, Audience, [Caller.ToUpperInvariant()], [HorizonCaller], [KevCaller], [RemovalCaller]));
                var pc = new Kintsugi.Domain.Entities.Host("PC-1", " 5cg4123abc ", "Windows 11 Pro", agentVersion: "0.44.0");
                pc.RecordHeartbeat(HostStatus.Online);
                pc.RecordDiskEncryption("on", DateTimeOffset.UtcNow);
                db.Hosts.Add(pc);
                var cve = Vulnerability.Create("CVE-2099-0001");
                cve.ApplyKevEntry(
                    new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero), false, null, null,
                    "Example Vendor Inc.", "Example App", "Example App Remote Code Execution");
                db.Vulnerabilities.Add(cve);
                var exposure = HostKevExposure.Create(pc.Id, "CVE-2099-0001", OwnFirstSeen);
                var refreshed = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
                var stamp = new KevExposureRefresh();
                var settings = VulnerabilitySettings.Create(true, null, null, null, null);
                settings.RecordKevRefresh("sample");
                db.VulnerabilitySettings.Add(settings);
                stamp.Record(refreshed, refreshed, 1, new KevCoverage
                {
                    CatalogueUtc = refreshed, ManagedDevices = 1, AssessedDevices = 1,
                    PendingDevices = 1, OperatingSystems = 1
                });
                db.KevExposureRefreshes.Add(stamp);
                exposure.Seen(refreshed, "Native product", "2.0");
                db.HostKevExposures.Add(exposure);
                db.SaveChanges();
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
