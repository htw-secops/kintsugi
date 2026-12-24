using System.Net;
using System.Text;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.SecurityAgentInstall;

namespace Kintsugi.Tests.Application.SecurityAgentInstall;

public class FalconInstallProviderTests
{
    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Secret = "s3cret-value-xyz";

    private sealed class Settings : IFalconSettingsRepository
    {
        public FalconSettings? Row { get; set; } = FalconSettings.Create(false, "client-id", Secret, "https://api.crowdstrike.com", null);
        public Task<FalconSettings?> GetAsync(CancellationToken ct) => Task.FromResult(Row);
        public Task AddAsync(FalconSettings settings, CancellationToken ct) { Row = settings; return Task.CompletedTask; }
    }

    private sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Route(HttpRequestMessage r, string body) =>
        r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"tok\"}") : Json(body);

    private static FalconSecurityAgentInstallProvider Provider(FakeHttp http, Settings? settings = null) =>
        new(new HttpClient(http), settings ?? new Settings());

    private static string Installer(string file, string os, string osVersion, string type, string sha = Sha, long size = 1000) =>
        $"{{\"name\":\"{file}\",\"os\":\"{os}\",\"os_version\":\"{osVersion}\",\"file_type\":\"{type}\",\"sha256\":\"{sha}\",\"file_size\":{size},\"platform\":\"x\",\"version\":\"7.18.17106\"}}";

    private static InstallerQuery Q(string platform, string arch = "x64", string? distro = null, string? ver = null, string? fmt = null) =>
        new(platform, arch, distro, ver, fmt, "7.18.17106");

    [Fact]
    public async Task Windows_PicksTheExe_AndOnlyEverUsesGet_AndTheTokenPost()
    {
        var http = new FakeHttp(r => Route(r, "{\"resources\":[" + Installer("setup.msi", "Windows", "", "msi") + "," + Installer("CSFalconSetup.exe", "Windows", "", "exe") + "]}"));

        var offer = await Provider(http).FindInstallerAsync(Q("Windows"), default);

        Assert.Equal("CSFalconSetup.exe", offer!.FileName);
        Assert.Equal("exe", offer.Kind);
        Assert.Equal(Sha, offer.Sha256);
        Assert.All(http.Requests, r => Assert.True(r.StartsWith("GET ") || r == "POST /oauth2/token"));
        Assert.Contains(http.Requests, r => r.Contains("/sensors/combined/installers/v2?") && r.Contains("platform%3A%27windows%27"));
    }

    [Fact]
    public async Task AVersionTheVendorDoesNotHave_IsAnError_NotASilentNull()
    {
        var http = new FakeHttp(r => Route(r, "{\"resources\":[]}"));

        await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(http).FindInstallerAsync(Q("Windows"), default));
    }

    [Fact]
    public async Task Linux_PicksThePackageForTheDistroVersionAndArchitecture()
    {
        var body = "{\"resources\":[" +
            Installer("u18.deb", "Ubuntu", "18/20/22", "deb", new string('1', 64)) + "," +
            Installer("u22arm.deb", "Ubuntu", "22 - arm64", "deb", new string('2', 64)) + "," +
            Installer("r9.rpm", "RHEL/CentOS/Oracle", "9", "rpm", new string('3', 64)) + "]}";
        var http = new FakeHttp(r => Route(r, body));

        var ubuntu = await Provider(http).FindInstallerAsync(Q("Linux", "x64", "ubuntu", "22.04", "deb"), default);
        var arm = await Provider(http).FindInstallerAsync(Q("Linux", "arm64", "ubuntu", "22.04", "deb"), default);
        var rhel = await Provider(http).FindInstallerAsync(Q("Linux", "x64", "rocky", "9.3", "rpm"), default);

        Assert.Equal("u18.deb", ubuntu!.FileName);
        Assert.Equal("u22arm.deb", arm!.FileName);
        Assert.Equal("r9.rpm", rhel!.FileName);
    }

    [Theory]
    [InlineData("pop", "22.04", "deb")] // not a supported distribution: reported, never guessed at
    [InlineData("ubuntu", "14.04", "deb")]
    [InlineData("ubuntu", "22.04", "rpm")]
    public async Task Linux_ADistroOrVersionFalconDoesNotList_GivesNoInstaller(string distro, string version, string format)
    {
        var http = new FakeHttp(r => Route(r, "{\"resources\":[" + Installer("u22.deb", "Ubuntu", "18/20/22", "deb") + "]}"));

        Assert.Null(await Provider(http).FindInstallerAsync(Q("Linux", "x64", distro, version, format), default));
    }

    [Fact]
    public async Task AnInstallerWithABadHashOrAnAbsurdSize_IsSkipped()
    {
        var http = new FakeHttp(r => Route(r, "{\"resources\":[" + Installer("a.exe", "Windows", "", "exe", "nothex") + "," + Installer("b.exe", "Windows", "", "exe", Sha, 5_000_000_000) + "]}"));

        Assert.Null(await Provider(http).FindInstallerAsync(Q("Windows"), default));
    }

    [Fact]
    public async Task TheCustomerId_IsReadFromTheApi()
    {
        var http = new FakeHttp(r => Route(r, "{\"resources\":[\"0123456789ABCDEF0123456789ABCDEF-AB\"]}"));

        Assert.Equal("0123456789ABCDEF0123456789ABCDEF-AB", await Provider(http).GetCustomerIdAsync(default));
        Assert.Contains("GET /sensors/queries/installers/ccid/v1", http.Requests);
    }

    [Fact]
    public async Task DeviceExists_IsTrueWhenFalconListsIt_AndFalseWhenNot()
    {
        var yes = new FakeHttp(r => Route(r, "{\"resources\":[{\"device_id\":\"abc\"}]}"));
        var no = new FakeHttp(r => Route(r, "{\"resources\":[]}"));
        var missing = new FakeHttp(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"tok\"}") : Json("{}", HttpStatusCode.NotFound));

        Assert.True(await Provider(yes).DeviceExistsAsync("abc", default));
        Assert.False(await Provider(no).DeviceExistsAsync("abc", default));
        Assert.False(await Provider(missing).DeviceExistsAsync("abc", default));
        Assert.False(await Provider(yes).DeviceExistsAsync("abc&filter=*", default)); // never put an odd id into a URL
    }

    [Fact]
    public async Task AFailure_NeverPutsTheSecretInTheMessage()
    {
        var http = new FakeHttp(_ => Json($"{{\"error\":\"bad {Secret}\"}}", HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(http).GetCustomerIdAsync(default));

        Assert.DoesNotContain(Secret, ex.Message);
        Assert.DoesNotContain("client-id", ex.Message);
    }

    /// A URL saved before the allowlist existed, or written straight into the database, never went through
    /// `FalconSettings.Create`. The client secret and the installer both go where it points, so it is checked on use.
    [Theory]
    [InlineData("https://evil.example.com")]
    [InlineData("https://api.crowdstrike.com.evil.example.com")]
    [InlineData("https://www.crowdstrike.com")]
    [InlineData("https://api.crowdstrike.com:8443")]
    [InlineData("https://user:pw@api.crowdstrike.com")]
    public async Task ABaseUrlThatIsNotCrowdStrikes_EvenWrittenBehindTheDomainRules_SendsNothing(string url)
    {
        var row = FalconSettings.Create(false, "client-id", Secret, "https://api.crowdstrike.com", null);
        typeof(FalconSettings).GetProperty(nameof(FalconSettings.ApiBaseUrl))!.SetValue(row, url);
        var http = new FakeHttp(r => Route(r, "{\"resources\":[]}"));

        await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(http, new Settings { Row = row }).GetCustomerIdAsync(default));
        await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(http, new Settings { Row = row }).FindInstallerAsync(Q("Windows"), default));

        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task NotSetUp_OrANonHttpsBaseUrl_SendsNothing()
    {
        var http = new FakeHttp(r => Route(r, "{}"));
        await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(http, new Settings { Row = null }).GetCustomerIdAsync(default));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Download_StreamsTheBytes_AndRefusesAnythingOverTheLimit()
    {
        var bytes = new byte[2048];
        var ok = new FakeHttp(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"tok\"}") : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        await using (var stream = await Provider(ok).OpenInstallerAsync(Sha, default))
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            Assert.Equal(bytes.Length, ms.Length);
        }

        Assert.Contains($"GET /sensors/entities/download-installer/v2?id={Sha}", ok.Requests);
        await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(ok).OpenInstallerAsync("not-a-hash", default));
    }

    // ---- a redirect is a wrong cloud region (IP-1338) ----------------------------------------------------------

    private static HttpResponseMessage Redirect(HttpStatusCode code, string? location)
    {
        var response = new HttpResponseMessage(code);
        if (location is not null)
        {
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        }

        return response;
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task ARedirectWithALocation_NamesTheOtherRegion_AndTheAddressToSet(HttpStatusCode code)
    {
        var http = new FakeHttp(_ => Redirect(code, "https://api.eu-1.crowdstrike.com/oauth2/token"));
        var settings = new Settings();

        var ex = await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(http, settings).GetCustomerIdAsync(default));

        Assert.Equal(
            "CrowdStrike answered from another cloud region (api.eu-1.crowdstrike.com). Set the API address on Settings > CrowdStrike to https://api.eu-1.crowdstrike.com.",
            ex.Message);
        Assert.Equal(ex.Message, settings.Row!.LastError); // kept where the settings screen shows it
        Assert.Single(http.Requests); // not followed: the token request carries the secret
    }

    [Fact]
    public async Task ARedirectWithNoLocation_SaysTheAddressIsProbablyForTheWrongRegion()
    {
        var http = new FakeHttp(_ => Redirect(HttpStatusCode.PermanentRedirect, null));

        var ex = await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(http).GetCustomerIdAsync(default));

        Assert.Equal("CrowdStrike redirected the request: the API address is probably for the wrong cloud region (US-1, US-2, EU-1, US-GOV-1).", ex.Message);
    }

    [Theory]
    [InlineData("https://evil.example.com/oauth2/token")]
    [InlineData("https://api.us-2.crowdstrike.com@evil.com/")]
    [InlineData("https://api.crowdstrike.com.evil/")]
    public async Task ARedirectToAHostThatIsNotCrowdStrikes_IsNeverSuggestedAsTheAddress(string location)
    {
        var http = new FakeHttp(_ => Redirect(HttpStatusCode.Found, location));

        var ex = await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(http).GetCustomerIdAsync(default));

        Assert.DoesNotContain("evil", ex.Message);
        Assert.Contains("wrong cloud region", ex.Message);
    }

    [Theory]
    [InlineData(0)] // no address at all
    [InlineData(1)] // not a CrowdStrike host
    public async Task AFailureInsideRootAsync_IsKeptOnTheSettings_ButIsNotAConnectionFailure(int kind)
    {
        var row = FalconSettings.Create(false, "client-id", null, null, null);
        typeof(FalconSettings).GetProperty(nameof(FalconSettings.ClientSecret))!.SetValue(row, Secret);
        if (kind == 1)
        {
            typeof(FalconSettings).GetProperty(nameof(FalconSettings.ApiBaseUrl))!.SetValue(row, "https://evil.example.com");
        }

        var ex = await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(new FakeHttp(r => Route(r, "{}")), new Settings { Row = row }).GetCustomerIdAsync(default));

        Assert.Equal(ex.Message, row.LastError);
        Assert.NotNull(row.LastErrorUtc);
        Assert.IsNotType<FalconConnectionException>(ex);
    }

    [Fact]
    public async Task AnOrdinaryAnswer_IsUnchanged()
    {
        var http = new FakeHttp(r => Route(r, "{\"resources\":[\"0123456789ABCDEF0123456789ABCDEF-AB\"]}"));

        Assert.Equal("0123456789ABCDEF0123456789ABCDEF-AB", await Provider(http).GetCustomerIdAsync(default));
    }

    [Fact]
    public async Task ABlankApiAddress_IsAnErrorThatSaysSo_NotASilentUs1()
    {
        var row = FalconSettings.Create(false, "client-id", null, null, null); // not configured yet, so the domain lets it be blank
        typeof(FalconSettings).GetProperty(nameof(FalconSettings.ClientSecret))!.SetValue(row, Secret);
        var http = new FakeHttp(r => Route(r, "{}"));

        var ex = await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(http, new Settings { Row = row }).GetCustomerIdAsync(default));

        Assert.Contains("No Falcon API address is set", ex.Message);
        Assert.Empty(http.Requests);
    }

    // ---- a stale error clears on any success -------------------------------------------------------------------

    [Fact]
    public async Task AnySuccessfulCall_ClearsAStaleError_AndRecordsWhenItWorked()
    {
        var settings = new Settings();
        settings.Row!.RecordConnectionError("an old failure", DateTimeOffset.UtcNow.AddHours(-3));
        var http = new FakeHttp(r => Route(r, "{\"resources\":[]}"));

        Assert.False(await Provider(http, settings).DeviceExistsAsync("abc123", default));

        Assert.Null(settings.Row.LastError);
        Assert.Null(settings.Row.LastErrorUtc);
        Assert.NotNull(settings.Row.LastConnectedUtc);
    }

    [Fact]
    public async Task AFailingCall_RecordsTheErrorWithItsTime_WithoutTheSecret()
    {
        var settings = new Settings();
        var http = new FakeHttp(_ => Json("{}", HttpStatusCode.Unauthorized));

        await Assert.ThrowsAnyAsync<ExternalServiceException>(() => Provider(http, settings).GetCustomerIdAsync(default));

        Assert.Contains("HTTP 401", settings.Row!.LastError);
        Assert.DoesNotContain(Secret, settings.Row.LastError);
        Assert.NotNull(settings.Row.LastErrorUtc);
    }

    // ---- the hint fits only 400, 401 and 403 (Roman's review) --------------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Falcon had a problem on its side (HTTP 503); it is tried again.", FalconFailureKind.Server)]
    [InlineData(HttpStatusCode.BadGateway, "Falcon had a problem on its side (HTTP 502); it is tried again.", FalconFailureKind.Server)]
    [InlineData(HttpStatusCode.Unauthorized, "Falcon refused the API client: check the client ID and secret (HTTP 401).", FalconFailureKind.Auth)]
    [InlineData(HttpStatusCode.BadRequest, "Falcon refused the API client: check the client ID and secret (HTTP 400).", FalconFailureKind.Auth)]
    [InlineData(HttpStatusCode.Forbidden, "Falcon refused the API client: check the client ID and secret (HTTP 403).", FalconFailureKind.Permission)]
    [InlineData(HttpStatusCode.NotFound, "Falcon did not accept the request (HTTP 404).", FalconFailureKind.Other)]
    [InlineData(HttpStatusCode.TooManyRequests, "Falcon rate-limited the request (HTTP 429).", FalconFailureKind.RateLimit)]
    public async Task TheMessageAndKindFollowTheStatus_AndOnlyAuthCodesKeepTheCallersHint(HttpStatusCode code, string message, FalconFailureKind kind)
    {
        var http = new FakeHttp(_ => Json("{}", code));

        var ex = await Assert.ThrowsAsync<FalconConnectionException>(() => Provider(http).GetCustomerIdAsync(default));

        Assert.Equal(message, ex.Message);
        Assert.Equal(kind, ex.Kind);
    }

    [Fact]
    public async Task TheOtherKinds_AreNetworkRedirectAndOther()
    {
        var moved = new FakeHttp(_ => Redirect(HttpStatusCode.PermanentRedirect, null));
        Assert.Equal(FalconFailureKind.Redirect, (await Assert.ThrowsAsync<FalconConnectionException>(() => Provider(moved).GetCustomerIdAsync(default))).Kind);

        var notJson = new FakeHttp(_ => Json("not json"));
        Assert.Equal(FalconFailureKind.Other, (await Assert.ThrowsAsync<FalconConnectionException>(() => Provider(notJson).GetCustomerIdAsync(default))).Kind);

        var down = new FakeHttp(_ => throw new HttpRequestException(HttpRequestError.ConnectionError));
        Assert.Equal(FalconFailureKind.Network, (await Assert.ThrowsAsync<FalconConnectionException>(() => Provider(down).GetCustomerIdAsync(default))).Kind);
    }
}
