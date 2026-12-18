using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Kintsugi.Infrastructure.Vulnerabilities;
using Kintsugi.Application.Common.Exceptions;

namespace Kintsugi.Tests.Infrastructure;

public class NvdApplicabilityTests
{
    private sealed class Canned(object body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
    }

    private static NvdClient Client(object body) =>
        new(new HttpClient(new Canned(body)), new NvdRateLimiter(), NullLogger<NvdClient>.Instance);

    private static string Name(string version, string product = "acrobat") =>
        $"cpe:2.3:a:adobe:{product}:{version}:*:*:*:*:*:*:*";

    private static async Task<bool> Included(string version, object[] matches, bool negate = false)
    {
        var configurations = new[] { new { @operator = "AND", nodes = new object[] {
            new { @operator = "OR", negate, cpeMatch = matches },
            new { @operator = "OR", cpeMatch = new[] { new { vulnerable = false, criteria = Name("*", "os") } } },
        } } };
        var client = Client(new { totalResults = 1, resultsPerPage = 1, startIndex = 0,
            vulnerabilities = new[] { new { cve = new { id = "CVE-2011-0609", configurations } } } });
        return (await client.GetCvesForCpeAsync(Name(version), null, CancellationToken.None)).Any();
    }

    [Theory]
    [InlineData("26.003.22210", false)]
    [InlineData("25.001.100", false)]
    [InlineData("9.4.3", false)]
    [InlineData("9.4.2", true)]
    [InlineData("9.0", true)]
    [InlineData("10.0", true)]
    [InlineData("10.0.1", true)]
    [InlineData("10.0.1.0", true)]
    [InlineData("26.0-beta", true)]
    public async Task AcrobatBranchesAreAlternatives(string version, bool included)
    {
        // The Acrobat branches of NVD CVE-2011-0609 plus an unrelated product.
        Assert.Equal(included, await Included(version, [
            new { vulnerable = true, criteria = Name("*"), versionStartIncluding = "9.0", versionEndIncluding = "9.4.2" },
            new { vulnerable = true, criteria = Name("10.0") },
            new { vulnerable = true, criteria = Name("10.0.1") },
            new { vulnerable = true, criteria = Name("*", "reader") },
        ]));
    }

    [Theory]
    [InlineData("1.2", false)]
    [InlineData("1.3", true)]
    [InlineData("1.9.9", true)]
    [InlineData("1.10", false)]
    [InlineData("1.11", false)]
    public async Task NumericExclusiveBounds(string version, bool included) =>
        Assert.Equal(included, await Included(version, [
            new { vulnerable = true, criteria = Name("*"), versionStartExcluding = "1.2", versionEndExcluding = "1.10" },
        ]));

    [Fact]
    public async Task UnknownApplicabilityNeverSuppressesACandidate()
    {
        var old = new { vulnerable = true, criteria = Name("1") };
        Assert.True(await Included("2", [old], negate: true));
        Assert.True(await Included("2", [old, new { vulnerable = true, criteria = Name("*") }]));
        Assert.True(await Included("2", [old, new { vulnerable = true, criteria = Name("*"), versionEndIncluding = "1rc" }]));
        Assert.True(await Included("2", [old, new { vulnerable = true, criteria = "unrecognized" }]));
        Assert.True(await Included("2", [new { vulnerable = true, criteria = Name("1", "other") }]));
        Assert.True(await Included("2", [new { vulnerable = false, criteria = Name("1") }]));
    }

    [Fact]
    public async Task ASingleCveLookupKeepsUnrelatedOrMalformedAnswersRetryable()
    {
        const string id = "CVE-2011-0609";
        var none = Client(new { totalResults = 0, vulnerabilities = Array.Empty<object>() });
        Assert.Null(await none.GetCveAsync(id, null, CancellationToken.None));
        var exact = Client(new { totalResults = 1, vulnerabilities = new[] { new { cve = new { id } } } });
        Assert.Equal(id, (await exact.GetCveAsync(id, null, CancellationToken.None))!.CveId);
        object[] invalid = [
            new { totalResults = 1, vulnerabilities = Array.Empty<object>() },
            new { totalResults = 0, vulnerabilities = new[] { new { cve = new { id } } } },
            new { totalResults = 1, vulnerabilities = new[] { new { cve = new { } } } },
            new { totalResults = 1, vulnerabilities = new[] { new { cve = new { id = "CVE-2099-1234" } } } },
        ];
        foreach (var response in invalid)
            await Assert.ThrowsAsync<ExternalServiceException>(() => Client(response).GetCveAsync(id, null, CancellationToken.None));
    }

    [Fact]
    public async Task TruncatedPageIsNotAConfirmedEmptyAssessment()
    {
        var client = Client(new { totalResults = 2, resultsPerPage = 0, startIndex = 0, vulnerabilities = Array.Empty<object>() });
        await Assert.ThrowsAsync<ExternalServiceException>(() => client.GetCvesForCpeAsync(Name("2"), null, CancellationToken.None));
    }

    [Fact]
    public async Task MissingPageMetadataOrRecordsCannotClearCachedFindings()
    {
        var row = new { cve = new { id = "CVE-2011-0609" } };
        object[] incomplete = [
            new { startIndex = 0, vulnerabilities = Array.Empty<object>() },
            new { totalResults = 0, vulnerabilities = Array.Empty<object>() },
            new { startIndex = 0, totalResults = 0, vulnerabilities = new[] { row } },
            new { startIndex = 0, totalResults = 1, vulnerabilities = new[] { new { cve = new { id = " " } } } },
            new { startIndex = 0, totalResults = 2, vulnerabilities = new[] { row, row } },
        ];
        foreach (var page in incomplete)
            await Assert.ThrowsAsync<ExternalServiceException>(() =>
                Client(page).GetCvesForCpeAsync(Name("2"), null, CancellationToken.None));

        var empty = Client(new { startIndex = 0, totalResults = 0, vulnerabilities = Array.Empty<object>() });
        Assert.Empty(await empty.GetCvesForCpeAsync(Name("2"), null, CancellationToken.None));
    }
}
