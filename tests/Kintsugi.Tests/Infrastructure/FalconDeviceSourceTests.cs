using System.Net;
using System.Text;
using System.Text.Json;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.FalconDevices;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>CrowdStrike's device list over a fake <see cref="HttpMessageHandler"/> with synthetic answers (IP-1320). Never the live API.</summary>
public class FalconDeviceSourceTests
{
    private sealed class Settings : IFalconSettingsRepository
    {
        public FalconSettings? Row { get; } = FalconSettings.Create(true, "client-id", "s3cret-value-xyz", "https://api.crowdstrike.com", null);
        public Task<FalconSettings?> GetAsync(CancellationToken ct) => Task.FromResult(Row);
        public Task AddAsync(FalconSettings settings, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeHttp(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string PathAndQuery, string Body, string? Auth)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, body, request.Headers.Authorization?.ToString()));
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string Page(string[] ids, string? offset, long total) =>
        JsonSerializer.Serialize(new { meta = new { pagination = new { offset, limit = 5000, total } }, resources = ids });

    private static string Details(IEnumerable<string> ids) => JsonSerializer.Serialize(new
    {
        resources = ids.Select(id => new
        {
            device_id = id, hostname = "PC-" + id, serial_number = " serial-" + id + " ", platform_name = "Windows", product_type_desc = "Workstation",
            first_seen = "2026-11-01T00:00:00Z", last_seen = "2026-12-21T10:00:00Z", status = "normal", reduced_functionality_mode = "no", agent_version = "7.18.1",
        }),
    });

    private static FalconDeviceSource Source(FakeHttp http) => new(new HttpClient(http), new Settings());

    private static HttpResponseMessage Route(HttpRequestMessage r, string body, Func<string, string?> scroll, Func<string[], string> details) =>
        r.RequestUri!.AbsolutePath switch
        {
            "/oauth2/token" => Json("{\"access_token\":\"tok\"}"),
            "/devices/queries/devices-scroll/v1" => Json(scroll(r.RequestUri.Query) ?? "{}"),
            "/devices/entities/devices/v2" => Json(details(JsonDocument.Parse(body).RootElement.GetProperty("ids").EnumerateArray().Select(e => e.GetString()!).ToArray())),
            _ => Json("{}", HttpStatusCode.NotFound),
        };

    [Fact]
    public async Task TwoPages_AreFollowedByTheOffsetToken_AndEveryDeviceReadWithItsFieldsMapped()
    {
        var http = new FakeHttp((r, b) => Route(r, b,
            q => q.Contains("offset=tok2") ? Page(["c"], "tok3", 3) : q.Contains("offset=tok3") ? Page([], "tok3", 3) : Page(["a", "b"], "tok2", 3),
            ids => Details(ids)));

        var devices = await Source(http).ListAsync(CancellationToken.None);

        Assert.Equal(["a", "b", "c"], devices.Select(d => d.DeviceId));
        Assert.Equal(("PC-a", "windows"[..0] + " serial-a ", "Windows", "Workstation"), (devices[0].Hostname, devices[0].Serial, devices[0].Platform, devices[0].ProductType));
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero), devices[0].LastSeenUtc);
        Assert.Equal(("normal", false, "7.18.1"), (devices[0].Containment, devices[0].ReducedFunctionality, devices[0].AgentVersion));
        Assert.All(http.Requests.Where(r => r.PathAndQuery != "/oauth2/token"), r => Assert.Equal("Bearer tok", r.Auth));
        Assert.Contains(http.Requests, r => r.PathAndQuery.StartsWith("/devices/queries/devices-scroll/v1?limit=5000", StringComparison.Ordinal));
        Assert.All(http.Requests.Where(r => r.PathAndQuery.StartsWith("/devices/entities", StringComparison.Ordinal)), r => Assert.Equal(HttpMethod.Post, r.Method));
    }

    [Fact]
    public async Task DetailsAreFetchedInBatchesOf500()
    {
        var all = Enumerable.Range(1, 2300).Select(i => "id" + i).ToArray();
        var http = new FakeHttp((r, b) => Route(r, b, _ => Page(all, null, all.Length), ids => Details(ids)));

        var devices = await Source(http).ListAsync(CancellationToken.None);

        Assert.Equal(2300, devices.Count);
        Assert.Equal(5, http.Requests.Count(r => r.PathAndQuery == "/devices/entities/devices/v2"));
    }

    [Fact]
    public async Task ATotalMismatch_Throws_BeforeAnyDetailIsAsked_AndTheMessageHasNoToken()
    {
        var http = new FakeHttp((r, b) => Route(r, b, _ => Page(["a", "b"], null, 5), ids => Details(ids)));

        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => Source(http).ListAsync(CancellationToken.None));

        Assert.Contains("2 device ids but reported 5", ex.Message);
        Assert.DoesNotContain("tok", ex.Message.Replace("token", string.Empty));
        Assert.DoesNotContain("s3cret", ex.Message);
        Assert.DoesNotContain(http.Requests, r => r.PathAndQuery.StartsWith("/devices/entities", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADetailsCountMismatch_Throws()
    {
        var http = new FakeHttp((r, b) => Route(r, b, _ => Page(["a", "b", "c"], null, 3), ids => Details(ids.Take(2))));
        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => Source(http).ListAsync(CancellationToken.None));
        Assert.Contains("2 of 3", ex.Message);
    }

    [Fact]
    public async Task AnHttpError_IsAnExternalServiceException_WithTheStatusAndNoSecret()
    {
        var http = new FakeHttp((r, b) => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"tok\"}") : Json("{}", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => Source(http).ListAsync(CancellationToken.None));
        Assert.Contains("403", ex.Message);
        Assert.DoesNotContain("s3cret", ex.Message);
    }

    [Fact]
    public void AReducedFunctionalityDevice_IsTrueOnlyForYes()
    {
        static FalconDeviceInfo? Parse(string mode) => FalconDeviceSource.Parse(JsonDocument.Parse($"{{\"device_id\":\"a\",\"reduced_functionality_mode\":\"{mode}\"}}").RootElement);
        Assert.True(Parse("yes")!.ReducedFunctionality);
        Assert.False(Parse("no")!.ReducedFunctionality);
        Assert.False(Parse("unknown")!.ReducedFunctionality);
        Assert.Null(FalconDeviceSource.Parse(JsonDocument.Parse("{}").RootElement));
    }

    /// <summary>A body with no Content-Length (a non-seekable stream, so chunked), as a server streaming its answer sends.</summary>
    private sealed class NonSeekable(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Streamed(byte[] body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NonSeekable(new MemoryStream(body))) };
        Assert.Null(response.Content.Headers.ContentLength);
        return response;
    }

    [Fact]
    public async Task AnUnboundedBody_IsRefusedOnceItPassesTheCap_AndOneUnderItIsRead()
    {
        var limit = (int)Kintsugi.Infrastructure.SecurityAgentInstall.FalconApi.MaxResponseBytes;

        var over = new string('a', limit + 1);
        await Assert.ThrowsAsync<ExternalServiceException>(() =>
            Kintsugi.Infrastructure.SecurityAgentInstall.FalconApi.ReadBodyAsync(Streamed(Encoding.UTF8.GetBytes(over)), CancellationToken.None));

        var exactly = new string('a', limit);
        Assert.Equal(limit, (await Kintsugi.Infrastructure.SecurityAgentInstall.FalconApi.ReadBodyAsync(Streamed(Encoding.UTF8.GetBytes(exactly)), CancellationToken.None)).Length);

        Assert.Equal("{\"é\":1}", await Kintsugi.Infrastructure.SecurityAgentInstall.FalconApi.ReadBodyAsync(Streamed(Encoding.UTF8.GetBytes("{\"é\":1}")), CancellationToken.None));
    }
}
