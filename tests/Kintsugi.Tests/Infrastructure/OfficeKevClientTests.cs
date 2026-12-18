using System.Net;
using System.Text;
using System.Text.Json;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kintsugi.Tests.Infrastructure;

public sealed class OfficeKevClientTests
{
    internal const string Title = "microsoft 365 apps for business - en-gb";
    internal const string Current = "16.0.22000.20002";
    private const string Fixed = "16.0.21000.20001";
    private const string Shared = "16.0.21000.20002";
    private const string Earlier = "16.0.20000.20001";
    private const string Cve = "CVE-2026-10001";
    private const string Other = "CVE-2026-10002";
    private const string Notes = """
        ---
        canonicalUrl: https://learn.microsoft.com/en-us/officeupdates/microsoft365-apps-security-updates
        ---
        Microsoft 365 Apps for enterprise, Microsoft 365 Apps for business
        ## December 8, 2026
        Current Channel: Version 2611 (Build 21000.20001) Monthly Enterprise Channel: Version 2611 (Build 21000.20002) Semi-Annual Enterprise Channel (receives Monthly Enterprise Channel builds): Version 2611 (Build 21000.20003)
        ### Outlook
        - [CVE-2026-10001](https://portal.msrc.microsoft.com/security-guidance/advisory/CVE-2026-10001)
        ## November 09, 2026
        Current Channel: Version 2610 (Build 20999.21111) Monthly Enterprise Channel: Version 2610 (Build 20999.21112) Semi-Annual Enterprise Channel: Version 2610 (Build 20999.21113)
        ### Word
        - [CVE-2026-10002](https://portal.msrc.microsoft.com/en-us/security-guidance/advisory/CVE-2026-10002)
        ## October 7, 2026
        There are no security updates for any channel this month.
        """;

    private sealed class ReleaseClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
    }

    private static string Releases(string condition)
    {
        object Channel(string name, params string[] versions) => new
        {
            channelId = name,
            latestVersion = versions[0],
            officeVersions = versions.Select(version => new
            {
                legacyVersion = version, buildVersion = version[5..],
                availabilityDate = version == Current ? "2026-12-15T00:00:00Z" : "2026-12-08T00:00:00Z"
            })
        };
        var channels = new List<object>
        {
            Channel("Current", Current, Fixed, Shared, Earlier),
            Channel("MonthlyEnterprise", Current, Shared),
            Channel("SemiAnnual", Current)
        };
        if (condition == "missing") channels.RemoveAt(2);
        if (condition == "duplicate") channels.Add(channels[0]);
        if (condition == "preview") channels.Add(Channel("CurrentPreview", Current));
        var text = JsonSerializer.Serialize(channels);
        return condition == "future" ? text.Replace("2026-12-15", "2026-12-19") : text;
    }

    private sealed class Responses(string releases, string notes, string condition) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            Assert.Null(request.Headers.Authorization);
            var json = request.RequestUri!.Host == "config.office.com";
            Assert.Equal(json ? "https://config.office.com/releases/v1.0/OfficeReleases" :
                "https://learn.microsoft.com/en-us/officeupdates/microsoft365-apps-security-updates?accept=text/markdown",
                request.RequestUri.AbsoluteUri);
            var type = json ? "application/json" : "text/markdown";
            Assert.Equal(type, request.Headers.Accept.ToString());
            return Task.FromResult(new HttpResponseMessage(condition == "partial" ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new StringContent(json ? releases : notes, Encoding.UTF8, condition == "html" ? "text/html" : type)
            });
        }
    }

    internal static HttpClient Source(string condition, string id)
    {
        var notes = Notes.Replace(Cve, id);
        notes = condition switch
        {
            "stale" => notes.Replace("2026", "2025"),
            "bad-link" => notes.Replace("advisory/" + id, "advisory/" + Other),
            "correction" => notes.Replace("advisory/" + id + ")", "advisory/" + id + ") (Fix was updated for this CVE)"),
            "last-correction" => notes.Split("## November")[0].TrimEnd() + " (Fix was updated for this CVE)",
            "last-repeat" => notes.Replace(Other, id),
            "no-advisories" => notes.Split("### Outlook")[0] + "### Outlook",
            "repeat" => notes.Replace("### Word", "### Word\n- [" + id + "](https://msrc.microsoft.com/security-guidance/advisory/" + id + ")"),
            "undated" => notes.Replace("December 8, 2026", "unavailable"),
            "missing-fix" => notes.Replace("Semi-Annual Enterprise Channel (receives Monthly Enterprise Channel builds)", "Other"),
            _ => notes
        };
        return new HttpClient(new Responses(Releases(condition), notes, condition));
    }

    internal static OfficeKevClient Client(HttpClient http) => new(http, new ReleaseClock());

    internal static async Task<OfficeKevEvidence> Read(string condition = "", string id = Cve)
    {
        using var http = Source(condition, id);
        return await Client(http).ReadAsync(default);
    }

    [Fact]
    public async Task RequireAnExactStableBuildAndAFixInEveryPossibleChannel()
    {
        var evidence = await Read();
        Assert.Contains(Cve, evidence.FixedIn(Title, Current));
        Assert.Contains(Cve, evidence.FixedIn(Title, Fixed));
        Assert.Contains(Other, evidence.FixedIn(Title, Fixed)); // cumulative security release
        Assert.DoesNotContain(Cve, evidence.FixedIn(Title, Shared)); // only one of two channels
        Assert.Empty(evidence.FixedIn(Title, Earlier));
        Assert.Empty(evidence.FixedIn(Title, "16.0.99999.99999"));
        Assert.Empty(evidence.FixedIn(Title, "16.0.22000.20002-beta"));
        Assert.Empty(evidence.FixedIn("microsoft 365 apps for business - en-gb helper", Current));
        Assert.Empty(evidence.FixedIn("microsoft office professional", Current));
        Assert.Contains(Cve, evidence.FixedIn("microsoft 365 apps for enterprise - en-us", Current));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("html")]
    [InlineData("duplicate")]
    [InlineData("future")]
    [InlineData("missing")]
    [InlineData("undated")]
    [InlineData("bad-link")]
    [InlineData("no-advisories")]
    [InlineData("stale")]
    public async Task InvalidDocumentsCannotReplaceValidatedEvidence(string condition) =>
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(condition));

    [Theory]
    [InlineData("preview")]
    [InlineData("repeat")]
    [InlineData("correction")]
    [InlineData("missing-fix")]
    public async Task AmbiguousEvidenceCannotCertifyARelease(string condition) =>
        Assert.DoesNotContain(Cve, (await Read(condition)).FixedIn(Title, Current));
}

public partial class KevExposureRepositoryTests
{
    [Theory]
    [InlineData("verified", 0)]
    [InlineData("old-inventory", 1)]
    [InlineData("expired-evidence", 1)]
    [InlineData("no-inventory", 1)]
    [InlineData("different-platform", 1)]
    [InlineData("missing-os", 1)]
    [InlineData("preview", 1)]
    [InlineData("conflicting-index", 1)]
    [InlineData("conflicting-query", 1)]
    [InlineData("second-copy", 1)]
    [InlineData("last-correction", 1)]
    [InlineData("last-repeat", 1)]
    public async Task OfficeFixNeedsCurrentCorroboratedInventoryAndNeverCreatesAnExposure(string reason, int held)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var clock = new Clock();
        const string name = OfficeKevClientTests.Title;
        const string version = OfficeKevClientTests.Current;
        var first = clock.Now.AddDays(-3);
        v.ApplyKevEntry(clock.Now.AddMonths(-1), null, false, null, null, "Microsoft", "Office");
        if (reason != "different-platform")
        {
            db.Entry(host).Property(h => h.OperatingSystem).CurrentValue = "Windows 11 Pro 24H2 (26100)";
            db.Entry(host).Property(h => h.OperatingSystemId).CurrentValue = null;
            db.Entry(host).Property(h => h.OperatingSystemVersionId).CurrentValue = "26100.1200";
        }
        var a = Assess(db, name, version);
        var mapping = db.CpeMappings.Local.Single();
        mapping.Confirm("microsoft", "365_apps", Kintsugi.Domain.Enums.CpeSuggestionSource.Manual);
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        if (reason == "no-inventory") db.Remove(receipt);
        if (reason == "old-inventory") receipt.Record(clock.Now.AddDays(-2), true);
        if (reason == "missing-os") receipt.RecordOperatingSystem(null);
        if (reason == "second-copy") receipt.Record(clock.Now, true, PackageScan.Omitted,
            [new(name, "16.0.20000.20001", true)], false);
        db.AddRange(new InstalledApplication(host.Id, name, version), Earlier(host, v, first, name));
        if (reason == "conflicting-query") db.Add(Proven(a, v));
        var store = Evidence(clock, v, (product, _) =>
            reason == "conflicting-index" && product.Product == "365_apps" ? true : null);
        var withdrawal = reason is "last-correction" or "last-repeat";
        var office = await OfficeKevClientTests.Read(withdrawal ? "" : reason, v.CveId);
        store.Publish(store.Current with
        {
            Office = office, OfficeUtc = reason == "expired-evidence" ? clock.Now.AddHours(-4) : clock.Now
        });
        if (withdrawal)
        {
            await db.SaveChangesAsync();
            var previous = clock.Now.AddHours(-1);
            store.Publish(store.Current with
            {
                OfficeUtc = previous, Windows = new WindowsKevEvidence([], []), WindowsUtc = clock.Now
            });
            Assert.Contains(v.CveId, office.FixedIn(name, version));
            foreach (var refresh in new[] { "partial", reason })
            {
                using var http = OfficeKevClientTests.Source(refresh, v.CveId);
                await using var services = new ServiceCollection().AddSingleton(db)
                    .AddSingleton(OfficeKevClientTests.Client(http)).BuildServiceProvider();
                using var worker = new KevEvidenceBackgroundService(services.GetRequiredService<IServiceScopeFactory>(),
                    store, clock, NullLogger<KevEvidenceBackgroundService>.Instance);
                await worker.RefreshAsync(services, Ct);
                // A failed download keeps its original deadline. A valid withdrawal replaces it immediately.
                Assert.Equal(refresh == "partial" ? previous : clock.Now, store.Current.OfficeUtc);
                Assert.Equal(refresh == "partial", store.Current.Office!.FixedIn(name, version).Contains(v.CveId));
            }
        }
        var result = await Refresh(db, clock, store);
        Assert.Empty(result.Findings);
        Assert.Equal(held, result.Refresh.Coverage!.HeldFindings);
        Assert.Equal(held, await db.KevDeviceClocks.CountAsync());
        if (held == 1) Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        Assert.True(result.Refresh.Coverage.Partial);
    }
}
