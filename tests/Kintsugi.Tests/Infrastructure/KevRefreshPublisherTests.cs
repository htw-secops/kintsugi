using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Moq;
using Kintsugi.Infrastructure.Ai.Engine;
using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.Tests.Infrastructure;

public sealed class KevRefreshPublisherTests
{
    private const string Topic = "projects/test-project/topics/native-kev";

    private sealed class Stub(HttpStatusCode status) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public JsonElement Hint { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (request.RequestUri!.AbsoluteUri == GoogleCloudAccessTokenProvider.TokenUrl)
            {
                Assert.Equal("Google", request.Headers.GetValues("Metadata-Flavor").Single());
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "stub", expires_in = 3600 }) };
            }
            Assert.Equal("https://pubsub.googleapis.com/v1/" + Topic + ":publish", request.RequestUri.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("Bearer stub", request.Headers.Authorization!.ToString());
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            var msg = Assert.Single(body.GetProperty("messages").EnumerateArray());
            var data = Assert.Single(msg.EnumerateObject());
            Assert.Equal("data", data.Name);
            Hint = JsonSerializer.Deserialize<JsonElement>(data.Value.GetBytesFromBase64());
            return new(status);
        }
    }

    private static KevRefreshPublisher Publisher(string? topic, Stub stub)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["KINTSUGI_KEV_TOPIC"] = topic }).Build();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(stub, false));
        return new(config, factory.Object, new GoogleCloudAccessTokenProvider(factory.Object));
    }

    [Fact]
    public async Task OnlySendsTheCommittedTimestampAndEventType()
    {
        var stub = new Stub(HttpStatusCode.OK);
        var now = new DateTimeOffset(2026, 12, 18, 17, 0, 0, TimeSpan.FromHours(11));
        await Publisher(Topic, stub).PublishAsync(now, CancellationToken.None);
        Assert.Equal(2, stub.Calls);
        Assert.Equal(2, stub.Hint.EnumerateObject().Count());
        Assert.Equal("kintsugi.kev.refreshed.v1", stub.Hint.GetProperty("type").GetString());
        var stamp = stub.Hint.GetProperty("synced_at").GetDateTimeOffset();
        Assert.Equal(TimeSpan.Zero, stamp.Offset);
        Assert.Equal(now, stamp);
    }

    [Fact]
    public async Task NoMetadataRequestWhenDisabledOrMisconfigured()
    {
        var stub = new Stub(HttpStatusCode.OK);
        await Publisher(null, stub).PublishAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publisher("https://invalid.invalid", stub)
            .PublishAsync(DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(0, stub.Calls);
    }

    [Fact]
    public async Task FailedPublicationIsReportedToTheWorker()
    {
        var stub = new Stub(HttpStatusCode.Forbidden);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Publisher(Topic, stub).PublishAsync(DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(2, stub.Calls);
    }
}
