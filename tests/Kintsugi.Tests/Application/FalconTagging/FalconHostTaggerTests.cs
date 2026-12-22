using System.Net;
using System.Text;
using System.Text.Json;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.FalconTagging;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.FalconTagging;

namespace Kintsugi.Tests.Application.FalconTagging;

public class FalconHostTaggerTests
{
    private sealed class Settings : IFalconSettingsRepository
    {
        public FalconSettings? Row { get; set; } = FalconSettings.Create(false, "client-id", "s3cret-value-xyz", "https://api.crowdstrike.com", null);
        public Task<FalconSettings?> GetAsync(CancellationToken ct) => Task.FromResult(Row);
        public Task AddAsync(FalconSettings settings, CancellationToken ct) { Row = settings; return Task.CompletedTask; }
    }

    private sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return respond(request);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Ok(HttpRequestMessage r) =>
        r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"tok\"}")
        // Falcon's UpdateDeviceTags is PATCH: anything else is refused, as the real API refuses it.
        : r.Method != HttpMethod.Patch ? Json("{}", HttpStatusCode.MethodNotAllowed)
        : Json("{\"resources\":[],\"errors\":[]}");

    /// <summary>Falcon's real answer: one {device_id, updated, code, error} per device, and errors[] for the call.</summary>
    private static HttpResponseMessage Answer(string resources, string errors = "[]") =>
        Json($"{{\"resources\":{resources},\"errors\":{errors}}}");

    private static FakeHttp Falcon(Func<HttpRequestMessage, HttpResponseMessage> tagChange) =>
        new(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"tok\"}") : tagChange(r));

    [Fact]
    public async Task Add_SendsTheOneTagAndNothingElse()
    {
        var http = new FakeHttp(Ok);

        await new FalconHostTagger(new HttpClient(http), new Settings()).SetTagAsync(["aid1", "aid2"], true, default);

        var post = Assert.Single(http.Requests, r => r.Path == "/devices/entities/devices/tags/v1");
        Assert.Equal(HttpMethod.Patch, post.Method);
        using var body = JsonDocument.Parse(post.Body);
        var root = body.RootElement;
        Assert.Equal(["action", "device_ids", "tags"], root.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal("add", root.GetProperty("action").GetString());
        Assert.Equal(["aid1", "aid2"], root.GetProperty("device_ids").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal([FalconTag.Name], root.GetProperty("tags").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal("FalconGroupingTags/kintsugi-noncompliant", FalconTag.Name);
    }

    [Fact]
    public async Task Remove_UsesTheSameTag()
    {
        var http = new FakeHttp(Ok);

        await new FalconHostTagger(new HttpClient(http), new Settings()).SetTagAsync(["aid1"], false, default);

        using var body = JsonDocument.Parse(http.Requests.Single(r => r.Path.EndsWith("/tags/v1")).Body);
        Assert.Equal("remove", body.RootElement.GetProperty("action").GetString());
        Assert.Equal(FalconTag.Name, body.RootElement.GetProperty("tags")[0].GetString());
    }

    [Fact]
    public async Task ManyDevices_GoInBatchesOfFiveHundred()
    {
        var http = new FakeHttp(Ok);
        var ids = Enumerable.Range(0, 1001).Select(i => $"aid{i}").ToList();

        await new FalconHostTagger(new HttpClient(http), new Settings()).SetTagAsync(ids, true, default);

        Assert.Equal(3, http.Requests.Count(r => r.Path.EndsWith("/tags/v1")));
    }

    [Fact]
    public async Task NoDevices_MeansNoCall()
    {
        var http = new FakeHttp(Ok);

        await new FalconHostTagger(new HttpClient(http), new Settings()).SetTagAsync([], true, default);

        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task ARefusal_IsAnExternalServiceError_WithoutTheSecret()
    {
        var refused = new FakeHttp(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"tok\"}") : Json("{}", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAnyAsync<ExternalServiceException>(() => new FalconHostTagger(new HttpClient(refused), new Settings()).SetTagAsync(["a"], true, default));
        Assert.Contains("Hosts Write", ex.Message);
        Assert.DoesNotContain("s3cret", ex.Message);
    }

    [Fact]
    public async Task ARedirect_NamesTheOtherRegion_IsNotFollowed_AndIsKeptOnTheSettings()
    {
        var settings = new Settings();
        var moved = new FakeHttp(_ => { var r = new HttpResponseMessage(HttpStatusCode.PermanentRedirect); r.Headers.Location = new Uri("https://api.eu-1.crowdstrike.com/oauth2/token"); return r; });

        var ex = await Assert.ThrowsAnyAsync<ExternalServiceException>(() => new FalconHostTagger(new HttpClient(moved), settings).SetTagAsync(["a"], true, default));

        Assert.Contains("another cloud region (api.eu-1.crowdstrike.com)", ex.Message);
        Assert.Equal(ex.Message, settings.Row!.LastError);
        Assert.Single(moved.Requests);
    }

    [Fact]
    public async Task ASuccessfulTagChange_ClearsAStaleError()
    {
        var settings = new Settings();
        settings.Row!.RecordConnectionError("old", DateTimeOffset.UtcNow.AddHours(-2));

        await new FalconHostTagger(new HttpClient(new FakeHttp(Ok)), settings).SetTagAsync(["a"], true, default);

        Assert.Null(settings.Row.LastError);
        Assert.NotNull(settings.Row.LastConnectedUtc);
    }

    [Fact]
    public async Task AnswerThatNamesNoDevice_FailsTheDevicesItCannotConfirm_NotTheWholeCall()
    {
        // Errors that say nothing about which devices, and no device listed as changed: none is confirmed, so each
        // is returned for a retry. It is not thrown, which would also stop every later batch.
        var vague = Falcon(_ => Json("{\"errors\":[{\"code\":404,\"message\":\"x\"}]}"));
        var failed = await new FalconHostTagger(new HttpClient(vague), new Settings()).SetTagAsync(["a", "b"], true, default);
        Assert.Equal(["a", "b"], failed.Order().ToArray());
    }

    [Fact]
    public async Task ADeviceFalconRefuses_IsReturned_AndTheOthersAreNot()
    {
        // The real shape: resources[] carries device_id and updated.
        var named = Falcon(_ => Answer("[{\"device_id\":\"good\",\"updated\":true,\"code\":200,\"error\":\"\"}]",
            "[{\"code\":400,\"message\":\"refused\",\"id\":\"bad\"}]"));
        var failed = await new FalconHostTagger(new HttpClient(named), new Settings()).SetTagAsync(["good", "bad"], true, default);
        Assert.Equal(["bad"], failed.ToArray());

        // Errors without ids, but one device listed as changed: the one not listed is the failed one.
        var byOmission = Falcon(_ => Answer("[{\"device_id\":\"good\",\"updated\":true}]", "[{\"code\":400,\"message\":\"refused\"}]"));
        failed = await new FalconHostTagger(new HttpClient(byOmission), new Settings()).SetTagAsync(["good", "gone"], true, default);
        Assert.Equal(["gone"], failed.ToArray());

        Assert.Empty(await new FalconHostTagger(new HttpClient(new FakeHttp(Ok)), new Settings()).SetTagAsync(["a"], true, default));
    }

    [Fact]
    public async Task UpdatedFalse_OrAPerDeviceError_FailsThatDevice_EvenWithNoTopLevelErrors()
    {
        var http = Falcon(_ => Answer(
            "[{\"device_id\":\"ok\",\"updated\":true,\"code\":200},{\"device_id\":\"no\",\"updated\":false},"
            + "{\"device_id\":\"err\",\"updated\":true,\"error\":\"Device not allowed\"},{\"device_id\":\"hi\",\"code\":403}]"));

        var failed = await new FalconHostTagger(new HttpClient(http), new Settings()).SetTagAsync(["ok", "no", "err", "hi"], true, default);

        Assert.Equal(["err", "hi", "no"], failed.Order().ToArray());
    }

    [Fact]
    public async Task AnEntryWithNoDeviceId_IsSkipped_AndDoesNotFailTheOthers()
    {
        var http = Falcon(_ => Answer("[{\"updated\":true},{\"device_id\":\"a\",\"updated\":true},{\"device_id\":null},{\"device_id\":\"b\",\"updated\":true}]"));

        var failed = await new FalconHostTagger(new HttpClient(http), new Settings()).SetTagAsync(["a", "b"], true, default);

        Assert.Empty(failed);
    }

    [Fact]
    public async Task RemovingATagFromADeviceFalconDoesNotHave_IsRemoved_ButAddingToOneIsAFailure()
    {
        // Per device: a 404 entry, listed or named in errors[].
        var perDevice = Falcon(_ => Answer("[{\"device_id\":\"gone\",\"updated\":false,\"code\":404,\"error\":\"not found\"},{\"device_id\":\"kept\",\"updated\":true}]",
            "[{\"code\":404,\"message\":\"unknown\",\"id\":\"gone2\"}]"));
        Assert.Empty(await new FalconHostTagger(new HttpClient(perDevice), new Settings()).SetTagAsync(["gone", "gone2", "kept"], false, default));
        var added = await new FalconHostTagger(new HttpClient(perDevice), new Settings()).SetTagAsync(["gone", "kept"], true, default);
        Assert.Equal(["gone"], added.ToArray());

        // The whole call answered 404: on removal nothing is left to remove; adding is refused as before.
        var notFound = Falcon(_ => Json("{\"errors\":[{\"code\":404,\"message\":\"not found\"}]}", HttpStatusCode.NotFound));
        Assert.Empty(await new FalconHostTagger(new HttpClient(notFound), new Settings()).SetTagAsync(["gone"], false, default));
        await Assert.ThrowsAnyAsync<ExternalServiceException>(() => new FalconHostTagger(new HttpClient(notFound), new Settings()).SetTagAsync(["gone"], true, default));
    }

    /// A URL saved before the allowlist existed, or written straight into the database, never went through
    /// `FalconSettings.Create`. The client secret and the tag change both go where it points, so it is checked on use.
    [Theory]
    [InlineData("https://evil.example.com")]
    [InlineData("https://api.crowdstrike.com.evil.example.com")]
    [InlineData("https://api.crowdstrike.com:8443")]
    [InlineData("https://user:pw@api.crowdstrike.com")]
    public async Task ABaseUrlThatIsNotCrowdStrikes_EvenWrittenBehindTheDomainRules_SendsNothing(string url)
    {
        var row = FalconSettings.Create(false, "client-id", "s3cret-value-xyz", "https://api.crowdstrike.com", null);
        typeof(FalconSettings).GetProperty(nameof(FalconSettings.ApiBaseUrl))!.SetValue(row, url);
        var http = new FakeHttp(Ok);

        await Assert.ThrowsAnyAsync<ExternalServiceException>(() => new FalconHostTagger(new HttpClient(http), new Settings { Row = row }).SetTagAsync(["a"], true, default));

        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task NotSetUp_SendsNothing()
    {
        var http = new FakeHttp(Ok);

        await Assert.ThrowsAnyAsync<ExternalServiceException>(() => new FalconHostTagger(new HttpClient(http), new Settings { Row = null }).SetTagAsync(["a"], true, default));

        Assert.Empty(http.Requests);
    }
}
