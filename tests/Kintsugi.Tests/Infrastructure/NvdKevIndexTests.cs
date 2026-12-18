using System.Net;
using System.Net.Http.Json;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kintsugi.Tests.Infrastructure;

public sealed class NvdKevIndexTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly KevProduct Chrome = new("a", "google", "chrome");
    private const string Browser = "cpe:2.3:a:google:chrome:*:*:*:*:*:*:*:*";
    private const string ChromeId = "CVE-2026-125350";

    private sealed class Pages(params object[] pages) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public Action<int>? OnRequest { get; init; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(request.RequestUri!);
            OnRequest?.Invoke(Requests.Count);
            token.ThrowIfCancellationRequested();
            var page = pages[Requests.Count - 1];
            return Task.FromResult(page as HttpResponseMessage ?? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(page)
            });
        }
    }

    private static NvdClient Client(Pages pages) =>
        new(new HttpClient(pages), new NvdRateLimiter(), NullLogger<NvdClient>.Instance);

    private static object Page(int startIndex, int totalResults, params object[] vulnerabilities) =>
        new { totalResults, startIndex, resultsPerPage = vulnerabilities.Length, vulnerabilities };

    private static object Advisory(string id, params object[] configurations) =>
        new { cve = new { id, published = "2026-11-01T13:30:00.000", configurations } };

    private static object Match(string criteria = Browser, string? upper = "157.0.8103.50", bool vulnerable = true) =>
        new { criteria, vulnerable, versionEndExcluding = upper };

    private static object One(params object[] cpeMatch) => new { nodes = new[] { new { @operator = "OR", cpeMatch } } };

    [Fact]
    public async Task NewCisaIdsCanSupplyVersionEvidenceBeforeTheNvdKevFlagAndRetryMissingRules()
    {
        const string late = "CVE-2026-1234", pending = "CVE-2026-1235", absent = "CVE-2026-1236";
        var bulk = Page(0, 1, Advisory(ChromeId, One(Match())));
        var pages = new Pages(bulk, Page(0, 2, Advisory(late, One(Match(upper: "145"))), Advisory(pending)),
            bulk, Page(0, 1, Advisory(pending, One(Match(upper: "158")))));
        var client = Client(pages);
        var index = await client.ReadKevAsync(null, [ChromeId, late, "private&x=1", late, pending, absent], Ct);
        Assert.Equal($"?cveIds={late},{pending},{absent}", pages.Requests[1].Query);
        Assert.True(index.Evaluate(Chrome, "144.0", "windows")[late]);
        Assert.False(index.Evaluate(Chrome, "145.0", "windows")[late]);
        Assert.Contains((Chrome, late), index.ApplicationRules);
        Assert.Contains(pending, index.Unresolved);
        Assert.DoesNotContain(absent, index.Published.Keys);
        Assert.DoesNotContain(index.ApplicationRules, r => r.Cve == pending);
        var next = await client.ReadKevAsync(null, [ChromeId, pending], Ct);
        Assert.True(next.Evaluate(Chrome, "157.1", "windows")[pending]);
        Assert.Empty(next.Unresolved);
    }

    [Fact]
    public async Task InvalidSupplementsNeverLeakAPartialRuleOrDiscardTheBulkIndex()
    {
        const string id = "CVE-2026-7777";
        var requested = Advisory(id, One(Match()));
        foreach (var supplement in new object[]
        {
            Page(0, 2, requested), Page(1, 1, requested), Page(0, 2, requested, requested),
            Page(0, 2, requested, Advisory("CVE-2026-8888", One(Match()))),
            new { totalResults = 1, startIndex = 0, resultsPerPage = 2, vulnerabilities = new[] { requested } },
            new HttpResponseMessage(HttpStatusCode.TooManyRequests),
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{") }
        })
        {
            var pages = new Pages(Page(0, 1, Advisory(ChromeId, One(Match()))), supplement);
            var index = await Client(pages).ReadKevAsync(null, [id, "CVE-2026-7778"], Ct);
            Assert.Equal(ChromeId, Assert.Single(index.Published).Key);
            Assert.Equal(ChromeId, Assert.Single(index.ApplicationRules).Cve);
        }
    }

    [Fact]
    public async Task SupplementsAreBoundedOptionalAndCancellable()
    {
        var bulk = Page(0, 1, Advisory(ChromeId, One(Match())));
        var ids = Enumerable.Range(1000, 101).Select(i => $"CVE-2026-{i}").ToArray();
        var pages = new Pages(bulk, Page(0, 0), bulk);
        var client = Client(pages);
        await client.ReadKevAsync(null, ids, Ct);
        Assert.Equal("?cveIds=" + string.Join(',', ids.Take(100)), pages.Requests[1].Query);
        await client.ReadKevAsync(null, [ChromeId, "CVE-2026-123&", "CVE-2026-" + new string('1', 50)], Ct);
        Assert.Equal(3, pages.Requests.Count);
        using var stop = new CancellationTokenSource();
        var cancelled = new Pages(bulk, Page(0, 0)) { OnRequest = i => { if (i == 2) stop.Cancel(); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(cancelled).ReadKevAsync(null, ids, stop.Token));
    }

    [Fact]
    public async Task MissingAdvisoriesRotateAcrossHourlyClientScopesEvenAfterSuccessOrFailure()
    {
        var ids = Enumerable.Range(1000, 201).Select(i => $"CVE-2026-{i}").ToArray();
        var bulk = Page(0, 1, Advisory(ChromeId, One(Match())));
        var pages = new Pages(bulk, Page(0, 1, Advisory(ids[0], One(Match()))),
            bulk, new HttpResponseMessage(HttpStatusCode.TooManyRequests),
            bulk, Page(0, 1, Advisory(ids[200], One(Match()))),
            bulk, Page(0, 0));
        var services = new ServiceCollection().AddSingleton<NvdRateLimiter>().AddSingleton<NvdSupplementRotation>();
        services.AddHttpClient<INvdKevClient, NvdClient>().ConfigurePrimaryHttpMessageHandler(() => pages);
        await using var provider = services.BuildServiceProvider();
        async Task<INvdKevIndex> Read(string[] active)
        {
            using var scope = provider.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<INvdKevClient>().ReadKevAsync("key", active, Ct);
        }

        var active = new[] { ChromeId, ids[0], "invalid" }.Concat(ids).ToArray();
        Assert.True((await Read(active)).Evaluate(Chrome, "1.0", "windows")[ids[0]]);
        Assert.Single((await Read(active)).Published);
        var third = await Read(active);
        Assert.True(third.Evaluate(Chrome, "1.0", "windows")[ids[200]]);
        Assert.DoesNotContain(ids[0], third.Published.Keys);
        await Read([ids[150], "CVE-2026-9000", ChromeId]);
        Assert.Equal(8, pages.Requests.Count);
        Assert.Equal("?cveIds=" + string.Join(',', ids.Take(100)), pages.Requests[1].Query);
        Assert.Equal("?cveIds=" + string.Join(',', ids.Skip(100).Take(100)), pages.Requests[3].Query);
        Assert.Equal("?cveIds=" + string.Join(',', ids.Take(99).Prepend(ids[200])), pages.Requests[5].Query);
        Assert.Equal("?cveIds=CVE-2026-9000," + ids[150], pages.Requests[7].Query);
    }

    [Fact]
    public async Task AllPagesOnceAndOnlyLocalVersionChecks()
    {
        var pages = new Pages(Page(0, 2, Advisory(ChromeId, One(Match()))),
            Page(1, 2, Advisory("CVE-2026-87491", One(Match(upper: "153.0.8010.36")))));
        var index = await Client(pages).ReadKevAsync(null, Ct);
        Assert.Equal(2, index.Published.Count);
        Assert.Equal(2, index.Evaluate(Chrome, "147.0.7727.116", "windows").Count(r => r.Value == true));
        Assert.True(index.Evaluate(Chrome, "157.0.8103.39", "windows")[ChromeId]);
        Assert.False(index.Evaluate(Chrome, "157.0.8103.50", "windows")[ChromeId]);
        Assert.False(index.Evaluate(Chrome, "157.0.8103.51", "windows")[ChromeId]);
        Assert.Null(index.Evaluate(Chrome, "157.0-beta", "windows")[ChromeId]);
        Assert.Equal(2, pages.Requests.Count);
        Assert.EndsWith("&startIndex=1", pages.Requests[1].Query);
        Assert.All(pages.Requests, uri =>
        {
            Assert.Contains("hasKev", uri.Query);
            Assert.DoesNotContain("chrome", uri.Query);
        });
    }

    [Fact]
    public async Task ExactAcrobatBranchesDoNotMatchModernVersions()
    {
        const string id = "CVE-2011-0609";
        const string prefix = "cpe:2.3:a:adobe:acrobat:";
        var product = new KevProduct("a", "adobe", "acrobat");
        var page = Page(0, 1, Advisory(id, One(
            new { vulnerable = true, criteria = prefix + "*:*:*:*:*:*:*:*", versionStartIncluding = "9.0", versionEndIncluding = "9.4.2" },
            Match(prefix + "10.0:*:*:*:*:*:*:*", null), Match(prefix + "10.0.1:*:*:*:*:*:*:*", null))));
        var index = await Client(new Pages(page)).ReadKevAsync(null, Ct);
        Assert.True(index.Evaluate(product, "9.4.2", null)[id]);
        Assert.True(index.Evaluate(product, "10.0.1", null)[id]);
        Assert.False(index.Evaluate(product, "9.4.3", null)[id]);
        Assert.False(index.Evaluate(product, "26.003.22210", null)[id]);
        Assert.Null(index.Evaluate(product, "26.0-beta", null)[id]);
    }

    [Theory]
    [InlineData("windows", true)]
    [InlineData("macos", true)]
    [InlineData("linux", true)]
    [InlineData("android", false)]
    [InlineData(null, null)]
    public async Task GenericPlatformPrerequisitesUseOnlyReportedFamily(string? platform, bool? expected)
    {
        var configuration = new
        {
            @operator = "AND",
            nodes = new[]
            {
                new { @operator = "OR", cpeMatch = new[] { Match(upper: "149.0.7827.103") } },
                new { @operator = "OR", cpeMatch = new[]
                {
                    Match("cpe:2.3:o:microsoft:windows:-:*:*:*:*:*:*:*", null, false),
                    Match("cpe:2.3:o:linux:linux_kernel:-:*:*:*:*:*:*:*", null, false),
                    Match("cpe:2.3:o:apple:macos:-:*:*:*:*:*:*:*", null, false)
                } }
            }
        };
        const string id = "CVE-2026-11645";
        var index = await Client(new Pages(Page(0, 1, Advisory(id, configuration)))).ReadKevAsync(null, Ct);
        Assert.Equal(expected, index.Evaluate(Chrome, "147.0.7727.116", platform)[id]);
        Assert.False(index.Evaluate(Chrome, "149.0.7827.103", platform)[id]);
    }

    [Fact]
    public async Task EnvironmentNegationWildcardsAndOtherArchitecturesAreNotActionableVersionProof()
    {
        var environment = new
        {
            @operator = "AND",
            nodes = new object[]
            {
                new { @operator = "OR", cpeMatch = new[] { Match() } },
                new { @operator = "OR", cpeMatch = new[] { Match("cpe:2.3:o:microsoft:windows_11:*:*:*:*:*:*:*:*", null, false) } }
            }
        };
        var page = Page(0, 8, Advisory(ChromeId, environment),
            Advisory("CVE-2026-1001", One(Match("cpe:2.3:a:google:chrome:*:*:*:*:*:*:arm64:*"))),
            Advisory("CVE-2026-1002", One(Match(upper: null))),
            Advisory("CVE-2026-1003", new { negate = true, nodes = new[] { new { cpeMatch = new[] { Match() } } } }),
            Advisory("CVE-2026-1004", One(Match("cpe:2.3:a:google:chrome:*:*:*:*:*:windows:*:*"))),
            Advisory("CVE-2026-1005", One(Match(upper: "2rc1"))),
            Advisory("CVE-2026-1006", One(Match(vulnerable: false))),
            Advisory("CVE-2026-1007"));
        var index = await Client(new Pages(page)).ReadKevAsync(null, Ct);
        var windows = index.Evaluate(Chrome, "147.1", "windows");
        Assert.Null(windows[ChromeId]);
        Assert.Null(windows["CVE-2026-1001"]);
        Assert.Null(windows["CVE-2026-1002"]);
        Assert.Null(windows["CVE-2026-1003"]);
        Assert.True(windows["CVE-2026-1004"]);
        Assert.Null(windows["CVE-2026-1005"]);
        Assert.False(index.Evaluate(Chrome, "147.1", "macos")[ChromeId]);
        Assert.False(index.Evaluate(Chrome, "147.1", "macos")["CVE-2026-1004"]);
        Assert.True(index.Unresolved.SetEquals(["CVE-2026-1006", "CVE-2026-1007"]));
    }

    [Fact]
    public async Task AConcreteQueryRequiresAnExplicitAffectedVersionAndAnUnambiguousUpgradeBound()
    {
        var pages = new Pages(Page(0, 3, Advisory(ChromeId, One(Match())),
            Advisory("CVE-2026-1001", One(Match(upper: null))),
            Advisory("CVE-2026-1002", One(Match(upper: "150.1"), Match(upper: "151.1")))));
        var records = await Client(pages).GetCvesForCpeAsync("cpe:2.3:a:google:chrome:147.1:*:*:*:*:*:*:*", null, Ct);
        Assert.Contains("cpeName=", Assert.Single(pages.Requests).Query);
        Assert.Contains("isVulnerable", pages.Requests[0].Query);
        Assert.True(records[0].VersionProven);
        Assert.Equal("157.0.8103.50", records[0].AffectedBeforeVersion);
        Assert.False(records[1].VersionProven);
        Assert.True(records[2].VersionProven);
        Assert.Null(records[2].AffectedBeforeVersion);
    }

    [Fact]
    public async Task QuotedDictionaryProductRoundTripsThroughVersionQueryAndApplicability()
    {
        const string prefix = @"cpe:2.3:a:microsoft:visual_c\+\+_redistributable:";
        var pages = new Pages(new { products = new[] { new { cpe = new { cpeName = prefix + "10.0.0:*:*:*:*:*:*:*", deprecated = false } } } },
            Page(0, 1, Advisory(ChromeId, One(Match(prefix + "*:*:*:*:*:*:*:*", "10.0.1")))));
        var client = Client(pages);
        var candidate = Assert.Single(await client.SearchCpeDictionaryAsync("Visual C++ Redistributable", "key", Ct));
        Assert.Equal("visual_c++_redistributable", candidate.Product);
        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, "runtime", "Runtime");
        mapping.Confirm(candidate.Vendor, candidate.Product, CpeSuggestionSource.Manual);
        var record = Assert.Single(await client.GetCvesForCpeAsync(mapping.ToCpeName("10.0.0"), "key", Ct));
        Assert.Contains("cpeName=" + prefix + "10.0.0:*:*:*:*:*:*:*&isVulnerable", Uri.UnescapeDataString(pages.Requests[1].Query));
        Assert.True(record.VersionProven);
        Assert.Equal("10.0.1", record.AffectedBeforeVersion);
    }

    [Fact]
    public async Task IncompleteDriftingAndDuplicatePagesCannotReplaceAnIndex()
    {
        var record = Advisory(ChromeId, One(Match()));
        var first = Page(0, 2, record);
        foreach (var pages in new[]
        {
            new Pages(Page(0, 0)), new Pages(first, Page(1, 2)), new Pages(first, Page(1, 3, record)),
            new Pages(first, Page(1, 2, record)), new Pages(first, Page(0, 2, record)),
            new Pages(Page(0, 1, Advisory("bad", One(Match())))),
            new Pages(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = JsonContent.Create(Page(0, 1, record)) })
        })
            await Assert.ThrowsAsync<ExternalServiceException>(() => Client(pages).ReadKevAsync(null, Ct));
    }

    [Theory]
    [InlineData("mozilla", "firefox", "esr")]
    [InlineData("google", "earth", "pro")]
    public async Task EditionSpecificVersionRequiresTheCorrectChannel(string vendor, string product, string edition)
    {
        var target = new KevProduct("a", vendor, product, edition);
        var prefix = $"cpe:2.3:a:{vendor}:{product}:*:*:*:*:";
        var response = Page(0, 2,
            Advisory(ChromeId, One(Match(prefix + "*:*:*:*", "160"))),
            Advisory("CVE-2025-12345", One(Match(prefix + edition + ":*:*:*", "151"))));
        var index = await Client(new Pages(response)).ReadKevAsync(null, Ct);
        var older = index.Evaluate(target, "150", "windows");
        Assert.Null(older[ChromeId]);
        Assert.True(older["CVE-2025-12345"]);
        Assert.False(index.Evaluate(target, "151", "windows")["CVE-2025-12345"]);
        var ordinary = index.Evaluate(target with { SoftwareEdition = null }, "150", "windows");
        Assert.True(ordinary[ChromeId]);
        Assert.Null(ordinary["CVE-2025-12345"]);
    }

    [Fact]
    public void OnlyExactReportingIdentitiesBypassTheMappingQueue()
    {
        const CpeSubjectKind app = CpeSubjectKind.Application;
        Assert.Equal(Chrome, KevProductIdentity.Resolve(app, "google chrome", null));
        Assert.Equal("firefox", KevProductIdentity.Resolve(app, "mozilla firefox (x64 en-us)", null)?.Product);
        Assert.Null(KevProductIdentity.Resolve(app, "google chrome remote desktop", null));
        Assert.Equal(new KevProduct("a", "mozilla", "firefox", "esr"),
            KevProductIdentity.Resolve(app, "mozilla firefox esr (x64 en-us)", null));
        Assert.Equal(new KevProduct("a", "google", "earth", "pro"), KevProductIdentity.Resolve(app, "google earth pro", null));
        Assert.Equal(new KevProduct("a", "adobe", "acrobat_reader_dc"), KevProductIdentity.Resolve(app, "adobe acrobat reader mui", null));
        Assert.Null(KevProductIdentity.Resolve(app, "adobeacrobatreadercoreapp", null));
        Assert.Null(KevProductIdentity.Resolve(app, "google earth pro updater", null));
        Assert.Null(KevProductIdentity.Resolve(app, "google credential provider for windows", null));
        Assert.Null(KevProductIdentity.Resolve(app, "mozilla firefox esr maintenance", null));
        Assert.Equal("7-zip", KevProductIdentity.Resolve(app, "7-zip 26.06 (x64)", null, "26.06")?.Product);
        Assert.Null(KevProductIdentity.Resolve(app, "7-zip 26.06 (x64)", null, "22.00"));
        Assert.Equal("winrar", KevProductIdentity.Resolve(app, "winrar 7.13 (64-bit)", null, "7.13")?.Product);
        Assert.Null(KevProductIdentity.Resolve(app, "winrar 7.13 beta", null, "7.13"));
        foreach (var title in new[] { "7-zip", "7-zip (x64)", "7-zip (x86)", "7-zip (arm64)" })
            Assert.Equal("7-zip", KevProductIdentity.Resolve(app, title, null, "24.09")?.Product);
        foreach (var title in new[] { "winrar", "winrar (64-bit)", "winrar (32-bit)" })
            Assert.Equal("winrar", KevProductIdentity.Resolve(app, title, null, "7.13")?.Product);
        Assert.Null(KevProductIdentity.Resolve(app, "winrar 7.13 (64-bit)", null, "7.12"));
        Assert.Equal("7-zip", KevProductIdentity.Resolve(app, "7-zip (x64)", null, "24.9")?.Product);
        Assert.Null(KevProductIdentity.Resolve(app, "7-zip (x64)", null, "unknown"));
        Assert.Null(KevProductIdentity.Resolve(app, "7-zip installer", null, "24.09"));
        Assert.Null(KevProductIdentity.Resolve(app, "winrar (x64)", null, "7.13"));
        Assert.Null(KevProductIdentity.Resolve(app, "winrar (64-bit)", null, "7.13-beta"));
        var mapping = CpeMapping.Discover(app, "google chrome", "Google Chrome");
        mapping.Suggest("unknown", "other", CpeSuggestionSource.Dictionary, null);
        Assert.Equal(Chrome, KevProductIdentity.Resolve(app, mapping.SubjectKey, mapping));
        Assert.False(mapping.IsAssessable);
        mapping.Confirm("test", "accepted", CpeSuggestionSource.Manual);
        Assert.Equal("accepted", KevProductIdentity.Resolve(app, mapping.SubjectKey, mapping)?.Product);
        mapping.Reset();
        Assert.Null(KevProductIdentity.Resolve(app, mapping.SubjectKey, mapping));
        mapping.MarkNotApplicable("Reviewed exclusion");
        Assert.Null(KevProductIdentity.Resolve(app, mapping.SubjectKey, mapping));
    }
}
