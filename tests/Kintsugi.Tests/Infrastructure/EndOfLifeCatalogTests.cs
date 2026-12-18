using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Kintsugi.Infrastructure.EndOfLife;

namespace Kintsugi.Tests.Infrastructure;

public class EndOfLifeCatalogTests
{
    private const string Ubuntu = """
        {"schema_version":"1.2.0","result":{"name":"ubuntu","label":"Ubuntu","releases":[
          {"name":"24.04","label":"24.04 'Noble Numbat' (LTS)","isEol":false,"eolFrom":"2029-05-31"},
          {"name":"20.04","label":"20.04 (LTS)","isEol":true,"eolFrom":"2025-05-31"},
          {"name":"26.10","label":"26.10","isEol":false,"eolFrom":null},
          {"label":"no name"}]}}
        """;

    [Fact]
    public void Parse_ReadsNamesLabelsAndDates_AndSkipsAReleaseWithNoName()
    {
        var p = EndOfLifeCatalog.Parse(Ubuntu)!;

        Assert.Equal("Ubuntu", p.Label);
        Assert.Equal(3, p.Releases.Count);
        Assert.Equal(new DateOnly(2029, 5, 31), p.Releases[0].EndOfLifeFrom);
        Assert.True(p.Releases[1].IsEol);
        Assert.Null(p.Releases[2].EndOfLifeFrom);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"result":{"releases":[]}}""")]
    public void Parse_GivesNull_WhenThereAreNoReleases(string json) => Assert.Null(EndOfLifeCatalog.Parse(json));

    private sealed class Handler : HttpMessageHandler
    {
        public int Calls;
        public bool Fail;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.StartsWith(EndOfLifeCatalog.BaseUrl, request.RequestUri!.ToString());
            return Task.FromResult(Fail ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Ubuntu) });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task GetAsync_AsksOncePerDay_AndKeepsAnOldCopyWhenTheSiteFails()
    {
        var handler = new Handler();
        var clock = new Clock();
        var catalog = new EndOfLifeCatalog(new Factory(handler), NullLogger<EndOfLifeCatalog>.Instance, clock);

        var first = await catalog.GetAsync(["ubuntu"], default);
        await catalog.GetAsync(["ubuntu"], default);
        Assert.Equal(1, handler.Calls);                                   // the second answer came from memory
        Assert.Equal(clock.Now, first.FetchedUtc);

        clock.Now = clock.Now.AddHours(25);
        handler.Fail = true;
        var later = await catalog.GetAsync(["ubuntu"], default);
        Assert.Equal(2, handler.Calls);                                   // asked again, the site failed
        Assert.True(later.Products.ContainsKey("ubuntu"));                // the old copy stands
        Assert.Equal(clock.Now.AddHours(-25), later.FetchedUtc);          // and says how old it is
    }

    [Fact]
    public async Task GetAsync_LeavesOutAProductItNeverGot_AndNeverAsksForAnOddName()
    {
        var handler = new Handler { Fail = true };
        var catalog = new EndOfLifeCatalog(new Factory(handler), NullLogger<EndOfLifeCatalog>.Instance, new Clock());

        var answer = await catalog.GetAsync(["ubuntu", "../etc/passwd"], default);

        Assert.Empty(answer.Products);
        Assert.Null(answer.FetchedUtc);
        Assert.Equal(1, handler.Calls);                                   // only the well-formed name was asked for
    }
}
