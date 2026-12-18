using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.Extensions.Caching.Memory;

namespace Kintsugi.Tests.Infrastructure;

public sealed class WindowsKevClientTests
{
    private const string Subject = "windows_11_26h2";
    private const string Cve = "CVE-2026-10001";
    private const string Other = "CVE-2026-10002";
    private const string Fixed = "10.0.26300.10248";
    private const string Url = "https://api.msrc.microsoft.com/cvrf/v3.0/cvrf/";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] Desktop = ["21945", "21946"];
    private static readonly string[] Server = ["12436", "12437"];
    private static readonly string[] Client24 = ["12389", "12390"];

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Stub(Func<string, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<string> Documents { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("application/json", request.Headers.Accept.ToString());
            var url = request.RequestUri!.AbsoluteUri;
            Assert.StartsWith(Url, url);
            var document = url[Url.Length..];
            Assert.Matches(@"\A[0-9]{4}-[A-Z][a-z]{2}\z", document);
            Documents.Add(document);
            return Task.FromResult(reply(document));
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    // Deliberately misleading CPE revisions. The fix comes from the requested CVE's vendor
    // remediation, joined by product ID. Names, casing and update subtypes follow MSRC v3.
    private static string Document(params object[] rows) => JsonSerializer.Serialize(new
    {
        ProductTree = new
        {
            FullProductName = new object[]
            {
                new { ProductID = "21945", Value = "Windows 11 Version 26H2 for ARM64-based Systems", CPE = "cpe:2.3:a:microsoft:windows_11:*:*:*:*:*:*:*:*" },
                new { ProductID = "21946", Value = "Windows 11 version 26H2 for x64-based Systems", CPE = "cpe:2.3:o:microsoft:windows_11_26H2:10.0.26300.1:*:*:*:*:*:x64:*" },
                new { ProductID = "12389", Value = "Windows 11 Version 24H2 for ARM64-based Systems" },
                new { ProductID = "12390", Value = "Windows 11 Version 24H2 for x64-based Systems" },
                new { ProductID = "12436", Value = "Windows Server 2025" },
                new { ProductID = "12437", Value = "Windows Server 2025 (Server Core installation)" },
                new { ProductID = "12097", Value = "Windows 10 Version 22H2 for x64-based Systems" },
                new { ProductID = "12098", Value = "Windows 10 Version 22H2 for ARM64-based Systems" },
                new { ProductID = "12099", Value = "Windows 10 Version 22H2 for 32-bit Systems" },
                new { ProductID = "office", Value = "Microsoft Office 2019" }
            }
        },
        Vulnerability = rows
    });

    private static object Fix(string? version = Fixed, string? kb = "5135566", string[]? ids = null,
        bool hotpatch = false, int type = 2) => new
    {
        Type = type, ProductID = ids ?? Desktop, FixedBuild = version, Description = new { Value = kb },
        SubType = hotpatch ? "Security Hotpatch Update" : "Security Update"
    };

    private static object Advisory(string cve = Cve, object[]? fixes = null, string[]? ids = null,
        string component = "Windows Kernel", string? title = null, int status = 3) => new
    {
        CVE = cve,
        Title = new { Value = title ?? component + " Elevation of Privilege Vulnerability" },
        Notes = new[] { new { Type = 7, Title = component, Value = component } },
        ProductStatuses = new[] { new { Type = status, ProductID = ids ?? Desktop } },
        Remediations = fixes ?? new[] { Fix() }
    };

    private static async Task<WindowsKevEvidence> Read(string body, params string[] ids)
    {
        var stub = new Stub(_ => Json(body));
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        return await client.ReadAsync(ids.ToDictionary(id => id, _ => Now), CancellationToken.None);
    }

    [Theory]
    [InlineData("10.0.26300.9999", true)]
    [InlineData("10.0.26300.10184", true)]
    [InlineData("10.0.26300.10185", null)]
    [InlineData("10.0.26300.10247", null)]
    [InlineData(Fixed, false)]
    [InlineData("10.0.26300.12000", false)]
    public async Task ComparesNumericRevisionsAcrossAllChannels(string version, bool? expected)
    {
        var body = Document(Advisory(fixes: [Fix("10.0.26300.10185", "5135659", hotpatch: true), Fix()]));
        var evidence = await Read(body, Cve);
        Assert.True(evidence.Complete);
        var decision = Assert.Single(evidence.Evaluate(Subject, version));
        Assert.Equal(expected, decision.Affected);
        if (expected == null)
        {
            Assert.NotNull(decision.Reason);
            Assert.Null(decision.Kb);
        }
        else
        {
            Assert.Equal(Fixed, decision.FixedVersion);
            Assert.Equal("KB5135566", decision.Kb);
        }
    }

    [Fact]
    public async Task JoinsByProductEvenWhenTheServerAndClientShareABuild()
    {
        var body = Document(
            Advisory(ids: [.. Server, .. Client24], fixes:
                [Fix("10.0.26100.34029", "KB5135001", Server), Fix("10.0.26100.10248", ids: Client24)]),
            Advisory(Other, [Fix("10.0.26100.34029", ids: Server)], Server));
        var evidence = await Read(body, Cve, Other);
        var client = evidence.Evaluate("windows_11_24h2", "10.0.26100.15000");
        Assert.False(client[0].Affected);
        Assert.Equal("10.0.26100.10248", client[0].FixedVersion);
        Assert.Null(client[1].Affected);
        Assert.Null(client[1].Kb);
        var server = evidence.Evaluate("windows_server_2025", "10.0.26100.15000");
        Assert.All(server, d => Assert.True(d.Affected));
        Assert.Equal("KB5135001", server[0].Kb);
    }

    [Theory]
    [InlineData(Subject, "10.0.26200.10000")]
    [InlineData(Subject, "10.0.26300")]
    [InlineData(Subject, "10.0.26300.+1")]
    [InlineData(Subject, "10.0.26300.10248 preview")]
    [InlineData(Subject, "10.0.26300.1.2")]
    [InlineData("windows_11", Fixed)]
    [InlineData("windows_11_25h2", Fixed)]
    [InlineData("windows_server_2025", Fixed)]
    public async Task NeverGuessesMissingOrContradictoryVersionFacts(string subject, string version)
    {
        var evidence = await Read(Document(Advisory()), Cve);
        var result = Assert.Single(evidence.Evaluate(subject, version));
        Assert.Null(result.Affected);
        Assert.NotNull(result.Reason);
        Assert.Null(result.FixedVersion);
    }

    [Fact]
    public async Task RequiresAllApplicableArchitecturesAndAConventionalChannel()
    {
        string[] windows10 = ["12097", "12098", "12099"];
        var body = Document(
            Advisory(ids: ["21946"], fixes: [Fix(ids: ["21946"])]),
            Advisory(Other, [Fix(hotpatch: true)]),
            Advisory("CVE-2026-10003", [Fix("10.0.19045.7943", ids: windows10)], windows10));
        var evidence = await Read(body, Cve, Other, "CVE-2026-10003");
        var desktop = evidence.Evaluate(Subject, "10.0.26300.1");
        Assert.Null(desktop[0].Affected);
        Assert.Null(desktop[1].Affected);
        Assert.True(evidence.Evaluate("windows_10_22h2", "10.0.19045.7942")[2].Affected);
    }

    [Fact]
    public async Task ADisagreementBetweenArchitecturesIsUnknownAtTheBoundary()
    {
        var evidence = await Read(Document(Advisory(fixes:
            [Fix(ids: ["21945"]), Fix("10.0.26300.10240", "5135000", ["21946"])])), Cve);
        Assert.True(Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10239")).Affected);
        Assert.Null(Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10240")).Affected);
        Assert.False(Assert.Single(evidence.Evaluate(Subject, Fixed)).Affected);
    }

    [Fact]
    public async Task WindowsHttpDriverUsesTheOperatingSystemBuildButIisStillRequiresComponentEvidence()
    {
        var body = Document(
            Advisory(component: "Windows HTTP.sys", title: "Windows HTTP.sys Information Disclosure Vulnerability",
                fixes: [Fix("10.0.26300.10185", "5135659", hotpatch: true), Fix()]),
            Advisory(Other, component: "Microsoft Internet Information Services",
                title: "Microsoft Internet Information Services Remote Code Execution Vulnerability"));
        var evidence = await Read(body, Cve, Other);
        var before = evidence.Evaluate(Subject, "10.0.26300.10184");
        Assert.True(before[0].Affected);
        Assert.Equal("KB5135566", before[0].Kb);
        Assert.Null(before[1].Affected);
        Assert.Null(evidence.Evaluate(Subject, "10.0.26300.10185")[0].Affected);
        Assert.False(evidence.Evaluate(Subject, Fixed)[0].Affected);
    }

    [Theory]
    [InlineData("Microsoft Internet Information Services", "Microsoft Internet Information Services Remote Code Execution Vulnerability")]
    [InlineData("Windows HTTPXsys", "Windows HTTP.sys Information Disclosure Vulnerability")]
    [InlineData("Windows HTTP.sys", "Microsoft Internet Information Services Remote Code Execution Vulnerability")]
    [InlineData("IIS", "Windows Kernel Elevation of Privilege Vulnerability")]
    [InlineData("Windows Hyper-V", "Windows Hyper-V Elevation of Privilege Vulnerability")]
    [InlineData("Unknown feature", "Windows Elevation of Privilege Vulnerability")]
    public async Task DoesNotAssertOptionalComponentsFromAnAffectedWindowsProduct(string component, string title)
    {
        var body = Document(Advisory(component: component, title: title));
        var evidence = await Read(body, Cve);
        var vulnerableBuild = Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10240"));
        Assert.Null(vulnerableBuild.Affected);
        Assert.NotNull(vulnerableBuild.Reason);
        Assert.Equal("KB5135566", vulnerableBuild.Kb);
        Assert.False(Assert.Single(evidence.Evaluate(Subject, Fixed)).Affected);
    }

    [Fact]
    public async Task MissingMalformedAndUnrelatedFixesCannotCreateRanges()
    {
        var body = Document(Advisory(fixes: [Fix(type: 3), Fix(ids: Server)]),
            Advisory(Other, [Fix("10.0.26300")]), Advisory("CVE-2026-10003", [Fix(), Fix(null, hotpatch: true)]),
            Advisory("CVE-2026-10004", [Fix(kb: "KB5135566 unrelated text")]));
        var evidence = await Read(body, Cve, Other, "CVE-2026-10003", "CVE-2026-10004");
        Assert.False(evidence.Complete);
        Assert.Equal(3, evidence.UnresolvedCount);
        var decisions = evidence.Evaluate(Subject, "10.0.26300.10000");
        Assert.All(decisions.Take(3), d => Assert.Null(d.Affected));
        Assert.True(decisions[3].Affected);
        Assert.Null(decisions[3].Kb);
    }

    [Fact]
    public async Task ExplicitExclusionsAndOtherProductsAreDistinctFromMalformedEvidence()
    {
        var body = Document(Advisory(fixes: Array.Empty<object>(), status: 4),
            Advisory(Other, Array.Empty<object>(), ["office"], "Microsoft Office"),
            Advisory("CVE-2026-10003", status: 4),
            new { CVE = "CVE-2026-10004", ProductStatuses = "invalid" },
            Advisory("CVE-2026-10005"));
        var evidence = await Read(body, Cve, Other, "CVE-2026-10003", "CVE-2026-10004", "CVE-2026-10005");
        Assert.Equal(2, evidence.UnresolvedCount);
        var decisions = evidence.Evaluate(Subject, "10.0.26300.10000");
        Assert.False(decisions[0].Affected);
        Assert.False(decisions[1].Affected);
        Assert.Null(decisions[2].Affected);
        Assert.Null(decisions[3].Affected);
        Assert.True(decisions[4].Affected);
    }

    [Fact]
    public async Task AComponentNoteCanNarrowAGenericWindowsTitle()
    {
        var body = Document(new
        {
            CVE = Cve,
            Title = new { Value = "Windows Remote Code Execution Vulnerability" },
            Notes = new[] { new { Type = 7, Title = "Windows", Value = "Internet Information Services" } },
            ProductStatuses = new[] { new { Type = 3, ProductID = Desktop } },
            Remediations = new[] { Fix() }
        });
        var evidence = await Read(body, Cve);
        Assert.Null(Assert.Single(evidence.Evaluate(Subject, "10.0.26300.1")).Affected);
    }

    [Fact]
    public async Task AUsableReleaseSurvivesAnIncompleteOneWithinTheSameCve()
    {
        var body = Document(Advisory(ids: [.. Desktop, .. Server],
            fixes: [Fix(), Fix("10.0.26100", ids: Server)]));
        var evidence = await Read(body, Cve);
        Assert.False(evidence.Complete);
        Assert.True(Assert.Single(evidence.Evaluate(Subject, "10.0.26300.1")).Affected);
        Assert.Null(Assert.Single(evidence.Evaluate("windows_server_2025", "10.0.26100.1")).Affected);
    }

    [Fact]
    public async Task AnInvalidProductDoesNotEraseUnrelatedEvidenceInTheSameDocument()
    {
        var body = Document(Advisory(), Advisory(Other, Array.Empty<object>(), ["office"]))
            .Replace("\"Value\":\"Microsoft Office 2019\"", "\"Value\":42");
        var evidence = await Read(body, Cve, Other);
        Assert.Equal(1, evidence.UnresolvedCount);
        var decisions = evidence.Evaluate(Subject, "10.0.26300.10000");
        Assert.True(decisions[0].Affected);
        Assert.Null(decisions[1].Affected);
    }

    [Fact]
    public async Task ReadsOnePublicDocumentAcrossClientsAndCachesFactsBeyondTheFirstSelection()
    {
        var stub = new Stub(_ => Json(Document(Advisory(), Advisory(Other), Advisory("CVE-2026-10003"))));
        using var http = new HttpClient(stub);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = new WindowsKevClient(http, cache, new Clock());
        var requested = new Dictionary<string, DateTimeOffset> { [Cve.ToLowerInvariant()] = Now };
        var first = await client.ReadAsync(requested, CancellationToken.None);
        requested[Other] = Now;
        using var secondClient = new WindowsKevClient(http, cache, new Clock());
        var second = await secondClient.ReadAsync(requested, CancellationToken.None);

        Assert.Equal("2026-Dec", Assert.Single(stub.Documents));
        Assert.Equal(Cve, Assert.Single(first.Evaluate(Subject, Fixed)).Cve);
        Assert.Equal(new[] { Cve, Other }, second.Evaluate(Subject, Fixed).Select(d => d.Cve));
    }

    [Fact]
    public async Task AFailedMonthPreservesOtherDecisionsAndCanBeRetried()
    {
        var attempts = 0;
        var stub = new Stub(month => month == "2026-Dec" ? Json(Document(Advisory())) :
            ++attempts == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(Document(Advisory(Other))));
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        var dates = new Dictionary<string, DateTimeOffset> { [Cve] = Now, [Other] = Now.AddMonths(-1) };

        var partial = await client.ReadAsync(dates, CancellationToken.None);
        Assert.False(partial.Complete);
        Assert.Equal(1, partial.UnresolvedCount);
        var decisions = partial.Evaluate(Subject, "10.0.26300.10000");
        Assert.True(decisions[0].Affected);
        Assert.Null(decisions[1].Affected);
        Assert.NotNull(decisions[1].Reason);

        var complete = await client.ReadAsync(dates, CancellationToken.None);
        Assert.True(complete.Complete);
        Assert.Equal(new[] { "2026-Dec", "2026-Nov", "2026-Nov" }, stub.Documents);
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("empty")]
    [InlineData("oversize")]
    [InlineData("network")]
    [InlineData("timeout")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("wrong-month")]
    [InlineData("partial-content")]
    [InlineData("duplicate-property")]
    public async Task AnUnavailableOrAmbiguousAdvisoryNeverGivesAnAllClear(string failure)
    {
        var stub = new Stub(_ =>
        {
            if (failure == "network") throw new HttpRequestException();
            if (failure == "timeout") throw new TaskCanceledException();
            if (failure == "malformed") return Json("{");
            if (failure == "partial-content")
            {
                var response = Json(Document(Advisory()));
                response.StatusCode = HttpStatusCode.PartialContent;
                return response;
            }
            if (failure == "duplicate-property")
                return Json("{\"ProductTree\":null," + Document(Advisory())[1..]);
            if (failure == "empty") return Json("{}");
            if (failure == "missing") return Json(Document(Advisory(Other)));
            if (failure == "duplicate") return Json(Document(Advisory(), Advisory()));
            if (failure == "wrong-month")
                return Json(Document(Advisory()).Replace("{\"ProductTree\"",
                    "{\"DocumentTracking\":{\"Identification\":{\"ID\":{\"Value\":\"2026-Feb\"}}},\"ProductTree\""));
            var large = Json(Document(Advisory()));
            large.Content.Headers.ContentLength = long.MaxValue;
            return large;
        });
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        var evidence = await client.ReadAsync(new Dictionary<string, DateTimeOffset> { [Cve] = Now }, CancellationToken.None);
        Assert.False(evidence.Complete);
        Assert.Equal(1, evidence.UnresolvedCount);
        Assert.Null(Assert.Single(evidence.Evaluate(Subject, Fixed)).Affected);
        Assert.Equal(stub.Documents.Count, stub.Documents.Distinct().Count());
    }

    [Fact]
    public async Task AnAdjacentReleaseCanResolvePublicationLagAcrossAYearBoundary()
    {
        var stub = new Stub(month => Json(Document(Advisory(month == "2025-Dec" ? Cve : Other))));
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        var january = new DateTimeOffset(2026, 2, 1, 1, 0, 0, TimeSpan.FromHours(2));
        var result = await client.ReadAsync(new Dictionary<string, DateTimeOffset> { [Cve] = january }, CancellationToken.None);
        Assert.True(result.Complete);
        Assert.Equal(new[] { "2026-Jan", "2025-Dec" }, stub.Documents);
    }

    [Fact]
    public async Task HistoricalWorkIsBoundedAndWarmReadsProgressToOlderMonths()
    {
        var entries = Enumerable.Range(0, 18).ToDictionary(i => $"CVE-2025-{20000 + i}", i => Now.AddMonths(-i));
        entries["CVE-2021-20018"] = Now.AddYears(-5);
        var byMonth = entries.ToDictionary(p => p.Value.ToString("yyyy-MMM", CultureInfo.InvariantCulture), p => p.Key);
        var stub = new Stub(month => Json(Document(Advisory(byMonth[month]))));
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        var cold = await client.ReadAsync(entries, CancellationToken.None);
        Assert.Equal(16, stub.Documents.Count);
        Assert.Equal(3, cold.UnresolvedCount);
        Assert.False(cold.Complete);
        Assert.True(cold.MoreDocumentsPending);
        var warm = await client.ReadAsync(entries, CancellationToken.None);
        Assert.True(warm.Complete);
        Assert.False(warm.MoreDocumentsPending);
        Assert.Equal(19, stub.Documents.Count);
        Assert.Contains("2021-Dec", stub.Documents);
    }

    [Fact]
    public async Task InvalidDatesAndIdentifiersNeverReachTheNetwork()
    {
        var stub = new Stub(_ => throw new InvalidOperationException());
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        var result = await client.ReadAsync(new Dictionary<string, DateTimeOffset>
        {
            [Cve] = Now.AddDays(1), [Other] = DateTimeOffset.MinValue, ["invalid"] = Now
        }, CancellationToken.None);
        Assert.Equal(3, result.UnresolvedCount);
        Assert.All(result.Evaluate(Subject, Fixed), d => Assert.Null(d.Affected));
        Assert.Empty(stub.Documents);
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        using var cancellation = new CancellationTokenSource();
        var stub = new Stub(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.ReadAsync(new Dictionary<string, DateTimeOffset> { [Cve] = Now }, cancellation.Token));
    }
}
