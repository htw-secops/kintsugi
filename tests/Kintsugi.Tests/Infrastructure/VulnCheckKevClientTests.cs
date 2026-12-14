using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.Tests.Infrastructure;

public class VulnCheckKevClientTests
{
    private sealed class Stub(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Seen { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static VulnCheckKevClient Client(Stub stub, string? token = "test-token-value") =>
        new(new HttpClient(stub), new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["VULNCHECK_API_TOKEN"] = token }).Build());

    private const string Body = """
        {"data":[
          {"vendorProject":"Rejetto","product":"hfs2","vulnerabilityName":"Rejetto hfs2 Template Injection",
           "shortDescription":"Remote code execution.","cve":["cve-2026-97359"],"date_added":"2026-10-03T00:00:00Z",
           "reported_exploited_by_vulncheck_canaries":true,
           "vulncheck_xdb":[{"clone_ssh_url":"git@github.com:someone/exploit.git"}]},
          {"vendorProject":"A","product":"B","cve":["not-a-cve","CVE-2026-1234","CVE-2026-5678"],"date_added":"2026-11-01T00:00:00Z"},
          {"vendorProject":"C","cve":["CVE-2026-1111"]}
        ]}
        """;

    [Fact]
    public async Task AsksTheFixedAddress_WithTheTokenInTheHeaderAndNotTheUrl()
    {
        var stub = new Stub(HttpStatusCode.OK, Body);

        await Client(stub).GetRecentAsync(new DateTimeOffset(2026, 12, 11, 5, 0, 0, TimeSpan.Zero), 100, CancellationToken.None);

        var url = stub.Seen!.RequestUri!.ToString();
        Assert.StartsWith(VulnCheckKevClient.IndexUrl, url);
        Assert.Contains("updatedAtStartDate=2026-12-11", url);
        Assert.DoesNotContain("test-token-value", url);
        Assert.Equal("Kintsugi", stub.Seen.Headers.UserAgent.ToString());
        Assert.Equal("Bearer", stub.Seen.Headers.Authorization!.Scheme);
        Assert.Equal("test-token-value", stub.Seen.Headers.Authorization.Parameter);
    }

    [Fact]
    public async Task ReadsEachCve_DropsABadId_AndAnEntryWithNoDate_AndKeepsNoExploitLink()
    {
        var entries = await Client(new Stub(HttpStatusCode.OK, Body)).GetRecentAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None);

        Assert.Equal(new[] { "CVE-2026-97359", "CVE-2026-1234", "CVE-2026-5678" }, entries.Select(e => e.CveId));
        Assert.True(entries[0].Canary);
        Assert.False(entries[1].Canary);
        Assert.Equal("Rejetto", entries[0].VendorProject);
        Assert.DoesNotContain(entries, e => e.ShortDescription?.Contains("github", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public async Task LongText_IsCut()
    {
        var body = "{\"data\":[{\"cve\":[\"CVE-2026-1000\"],\"date_added\":\"2026-10-03T00:00:00Z\",\"shortDescription\":\""
            + new string('x', 5000) + "\"}]}";

        var entry = Assert.Single(await Client(new Stub(HttpStatusCode.OK, body)).GetRecentAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None));

        Assert.Equal(1000, entry.ShortDescription!.Length);
    }

    [Fact]
    public async Task ARefusal_ThrowsWithTheStatusOnly_NotTheBody()
    {
        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() =>
            Client(new Stub(HttpStatusCode.Unauthorized, "echo test-token-value")).GetRecentAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None));

        Assert.Contains("401", ex.Message);
        Assert.DoesNotContain("test-token-value", ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task WithoutAToken_ItIsNotConfigured_AndRefusesToAsk(string? token)
    {
        var client = Client(new Stub(HttpStatusCode.OK, Body), token);

        Assert.False(client.IsConfigured);
        await Assert.ThrowsAsync<ExternalServiceException>(() => client.GetRecentAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None));
    }
}
