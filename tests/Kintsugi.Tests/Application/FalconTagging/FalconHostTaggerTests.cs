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
        public FalconSettings? Row { get; set; } = FalconSettings.Create(false, "client-id", "s3cret-value-xyz", null, null);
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
    public async Task ARefusal_OrAnErrorInTheAnswer_IsAnExternalServiceError_WithoutTheSecret()
    {
        var refused = new FakeHttp(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"tok\"}") : Json("{}", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => new FalconHostTagger(new HttpClient(refused), new Settings()).SetTagAsync(["a"], true, default));
        Assert.Contains("Hosts Write", ex.Message);
        Assert.DoesNotContain("s3cret", ex.Message);

        // Errors that say nothing about which devices cannot be matched, so the whole batch fails.
        var vague = new FakeHttp(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"tok\"}") : Json("{\"errors\":[{\"code\":404,\"message\":\"x\"}]}"));
        await Assert.ThrowsAsync<ExternalServiceException>(() => new FalconHostTagger(new HttpClient(vague), new Settings()).SetTagAsync(["a"], true, default));
    }

    [Fact]
    public async Task ADeviceFalconRefuses_IsReturned_AndTheOthersAreNot()
    {
        var named = new FakeHttp(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"tok\"}")
            : Json("{\"resources\":[{\"id\":\"good\",\"updated\":true}],\"errors\":[{\"code\":404,\"message\":\"unknown\",\"id\":\"gone\"}]}"));
        var failed = await new FalconHostTagger(new HttpClient(named), new Settings()).SetTagAsync(["good", "gone"], false, default);
        Assert.Equal(["gone"], failed.ToArray());

        // Errors without ids, but some devices listed as changed: the ones not listed are the failed ones.
        var byOmission = new FakeHttp(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"tok\"}")
            : Json("{\"resources\":[{\"id\":\"good\"}],\"errors\":[{\"code\":404,\"message\":\"unknown\"}]}"));
        failed = await new FalconHostTagger(new HttpClient(byOmission), new Settings()).SetTagAsync(["good", "gone"], false, default);
        Assert.Equal(["gone"], failed.ToArray());

        Assert.Empty(await new FalconHostTagger(new HttpClient(new FakeHttp(Ok)), new Settings()).SetTagAsync(["a"], true, default));
    }

    [Fact]
    public async Task NotSetUp_SendsNothing()
    {
        var http = new FakeHttp(Ok);

        await Assert.ThrowsAsync<ExternalServiceException>(() => new FalconHostTagger(new HttpClient(http), new Settings { Row = null }).SetTagAsync(["a"], true, default));

        Assert.Empty(http.Requests);
    }
}
