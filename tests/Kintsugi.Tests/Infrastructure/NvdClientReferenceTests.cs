using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.Tests.Infrastructure;

public class NvdClientReferenceTests
{
    private sealed class Canned(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
    }

    private static async Task<IReadOnlyList<Kintsugi.Domain.Entities.NvdReference>> References(string referencesJson)
    {
        var json = "{\"totalResults\":1,\"resultsPerPage\":1,\"startIndex\":0,\"vulnerabilities\":[{\"cve\":{\"id\":\"CVE-2026-0001\","
            + "\"published\":\"2026-12-01T00:00:00.000\",\"lastModified\":\"2026-12-02T00:00:00.000\","
            + "\"descriptions\":[{\"lang\":\"en\",\"value\":\"d\"}],\"references\":" + referencesJson + "}}]}";
        var client = new NvdClient(new HttpClient(new Canned(json)), new NvdRateLimiter(), NullLogger<NvdClient>.Instance);
        return (await client.GetCvesForCpeAsync("cpe:2.3:a:x:y:1:*:*:*:*:*:*:*", "key", CancellationToken.None)).Single().References!;
    }

    [Fact]
    public async Task KeepsOnlyHttpsLinks_TaggedMitigationVendorAdvisoryOrPatch()
    {
        var refs = await References("""
            [
              {"url":"https://vendor.example/advisory","tags":["Vendor Advisory","Third Party Advisory"]},
              {"url":"http://vendor.example/patch","tags":["Patch"]},
              {"url":"https://github.example/fix","tags":["Patch","Issue Tracking"]},
              {"url":"https://mirror.example/workaround","tags":["Mitigation"]},
              {"url":"https://blog.example/post","tags":["Exploit","Third Party Advisory"]},
              {"url":"https://notags.example/","tags":[]},
              {"url":"https://vendor.example/advisory","tags":["Patch"]},
              {"url":"javascript:alert(1)","tags":["Patch"]},
              {"tags":["Patch"]}
            ]
            """);

        Assert.Equal(
            ["https://vendor.example/advisory", "https://github.example/fix", "https://mirror.example/workaround"],
            refs.Select(r => r.Url));
        Assert.Equal(["Vendor Advisory"], refs[0].Tags);
        Assert.Equal(["Patch"], refs[1].Tags);
    }

    [Fact]
    public async Task KeepsAtMostTen()
    {
        var many = string.Join(",", Enumerable.Range(0, 15).Select(i => $"{{\"url\":\"https://v{i}.example/\",\"tags\":[\"Patch\"]}}"));

        Assert.Equal(10, (await References($"[{many}]")).Count);
    }

    [Fact]
    public async Task ARecordWithNoReferences_GivesNone()
    {
        Assert.Empty(await References("[]"));
    }
}
