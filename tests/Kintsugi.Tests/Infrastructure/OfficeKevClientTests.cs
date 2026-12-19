using System.Net;
using System.Text;
using System.Text.Json;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Persistence;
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
    private const string Newer = "CVE-2026-10003";
    internal const string Serviced = "16.0.21000.20032";
    // November's Monthly Enterprise security build. The release service below no longer lists it.
    internal const string Retired = "16.0.20999.21112";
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

    internal static async Task<OfficeKevEvidence> RollingRelease(string condition, string id = Cve)
    {
        const string next = "16.0.21000.20054";
        object Row(string version, int day, string? label = "2611") => new
        {
            legacyVersion = version, buildVersion = version[5..], releaseVersion = label,
            availabilityDate = $"2026-12-{day:00}T00:00:00Z"
        };
        object Channel(string name, string security)
        {
            var check = name == "SemiAnnual";
            var rows = new List<object>();
            if (condition != "before") rows.Add(Row(next, 17));
            if (!check || condition != "missing-security")
                rows.Add(Row(check && condition == "wrong-channel" ? Fixed : security,
                    check && condition == "date-mismatch" ? 7 : 8,
                    check && condition == "security-label" ? "2610" : "2611"));
            rows.Add(Row(Serviced, check && condition == "same-day" ? 8 : 15,
                check && condition == "missing-label" ? null : check && condition == "release-label" ? "2610" : "2611"));
            return new { channelId = name, latestVersion = condition == "before" ? Serviced : next, officeVersions = rows };
        }
        var channels = new List<object>
        {
            Channel("Current", Fixed), Channel("MonthlyEnterprise", Shared), Channel("SemiAnnual", "16.0.21000.20003")
        };
        if (condition == "preview") channels.Add(Channel("CurrentPreview", Fixed));
        var releases = JsonSerializer.Serialize(channels);
        var notes = Notes.Replace(Cve, id);
        switch (condition)
        {
            case "corrected-date":
            case "duplicate-date":
            case "different-channel":
                // A separate section supplies no surviving CVE. Its release claims still
                // matter if it gives the same channel and revision a different date.
                var disputed = condition == "different-channel" ? "21000.20002" : "21000.20001";
                var advisory = condition == "duplicate-date" ? Other : Newer;
                var correction = condition == "duplicate-date" ? "" : " (Fix was updated for this CVE)";
                notes = notes.Replace("## November 09, 2026", $"""
                    ## December 6, 2026
                    Current Channel: Version 2611 (Build {disputed}) Monthly Enterprise Channel: Version 2611 (Build 21000.20011) Semi-Annual Enterprise Channel: Version 2611 (Build 21000.20012)
                    ### Excel
                    - [{advisory}](https://msrc.microsoft.com/security-guidance/advisory/{advisory}){correction}
                    ## November 09, 2026
                    """);
                break;
            case "intervening-fix":
                notes = notes.Replace("## December 8, 2026", """
                    ## December 12, 2026
                    Current Channel: Version 2611 (Build 21000.20021) Monthly Enterprise Channel: Version 2611 (Build 21000.20022) Semi-Annual Enterprise Channel: Version 2611 (Build 21000.20023)
                    ### Excel
                    - [CVE-2026-10003](https://msrc.microsoft.com/security-guidance/advisory/CVE-2026-10003)
                    ## December 8, 2026
                    """);
                break;
            case "conflicting-labels":
                notes = notes.Replace("Current Channel: Version 2611",
                    "Current Channel: Version 2610 (Build 21000.20001) Current Channel: Version 2611");
                break;
            case "wrong-branch":
                releases = releases.Replace("21000.20003", "20998.20003");
                notes = notes.Replace("21000.20003", "20998.20003");
                break;
            case "notes-label":
                notes = notes.Replace("2611 (Build 21000.20003)", "2610 (Build 21000.20003)");
                break;
            case "withdrawn":
                notes = notes.Replace("advisory/" + id + ")", "advisory/" + id + ") (Fix was updated for this CVE)");
                break;
            case "repeated":
                notes = notes.Replace(Other, id);
                break;
        }
        using var http = new HttpClient(new Responses(releases, notes, ""));
        return await Client(http).ReadAsync(default);
    }

    // Microsoft's release service keeps only a few recent builds per channel. Its security
    // notes keep every one. Put `id` in November's section, or December's when `later`.
    internal static async Task<OfficeKevEvidence> RetiredRelease(string condition, string id, bool later = false)
    {
        var notes = later ? Notes.Replace(Cve, id) : Notes.Replace(Other, id);
        var releases = System.Text.Json.Nodes.JsonNode.Parse(Releases(""))!.AsArray();
        switch (condition)
        {
            case "relisted":
                // The same channel and build under a second date and label cannot date the build.
                notes = notes.Replace("## October 7, 2026", """
                    ## October 13, 2026
                    Current Channel: Version 2610 (Build 20999.21101) Monthly Enterprise Channel: Version 2609 (Build 20999.21112) Semi-Annual Enterprise Channel: Version 2609 (Build 20999.21103)
                    ### Excel
                    - [CVE-2026-10004](https://msrc.microsoft.com/security-guidance/advisory/CVE-2026-10004)
                    ## October 7, 2026
                    """);
                break;
            case "withdrawn":
                notes = notes.Replace("advisory/" + id + ")", "advisory/" + id + ") (Fix was updated for this CVE)");
                break;
            case "preview-only":
                releases.Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["channelId"] = "CurrentPreview", ["latestVersion"] = Retired,
                    ["officeVersions"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                    {
                        ["legacyVersion"] = Retired, ["buildVersion"] = Retired[5..],
                        ["availabilityDate"] = "2026-11-09T00:00:00Z"
                    })
                });
                break;
        }
        using var http = new HttpClient(new Responses(releases.ToJsonString(), notes, ""));
        return await Client(http).ReadAsync(default);
    }

    [Fact]
    public async Task ASecurityBuildTheReleaseServiceDroppedKeepsOnlyFixesPublishedByItsRelease()
    {
        var evidence = await Read();
        Assert.True(evidence.FixedIn(Title, Retired).SetEquals([Other]));
        // December's Semi-Annual security build is cumulative over November's fix.
        Assert.True(evidence.FixedIn(Title, "16.0.21000.20003").SetEquals([Cve, Other]));
        // A later revision of the same branch is not in the notes and proves nothing.
        Assert.Empty(evidence.FixedIn(Title, "16.0.20999.21120"));
        Assert.Empty(evidence.FixedIn("microsoft office professional", Retired));
    }

    [Theory]
    [InlineData("relisted")]
    [InlineData("withdrawn")]
    [InlineData("preview-only")]
    public async Task ADroppedSecurityBuildNeedsOneUnambiguousSurvivingProductionRelease(string condition) =>
        Assert.Empty((await RetiredRelease(condition, Other)).FixedIn(Title, Retired));

    [Fact]
    public async Task ADroppedSecurityBuildCannotLendItsFixesToAMaintenanceBuild()
    {
        // Serviced inherits only through a baseline both documents still list. Missing
        // from the release service, the Semi-Annual baseline is now dated by the notes
        // alone. That proves its own fixes, never the next revision's.
        var evidence = await RollingRelease("missing-security");
        Assert.Contains(Cve, evidence.FixedIn(Title, "16.0.21000.20003"));
        Assert.Empty(evidence.FixedIn(Title, Serviced));
    }

    [Theory]
    [InlineData("corrected-date", false)]
    [InlineData("duplicate-date", false)]
    [InlineData("different-channel", true)]
    public async Task AConflictingDateOnlyDisqualifiesTheSameChannelAndBuild(string condition, bool valid)
    {
        var evidence = await RollingRelease(condition);
        Assert.Equal(valid, evidence.FixedIn(Title, Fixed).Contains(Cve));
        Assert.Equal(valid, evidence.FixedIn(Title, Serviced).Contains(Cve));
        Assert.DoesNotContain(Newer, evidence.FixedIn(Title, Serviced));
    }

    [Fact]
    public async Task AVerifiedBaselineDoesNotProveLaterFixesFromRevisionNumbersAlone()
    {
        var evidence = await RollingRelease("intervening-fix");
        var verified = evidence.FixedIn(Title, Serviced);
        Assert.Contains(Cve, verified);
        Assert.DoesNotContain(Newer, verified);
        Assert.Contains(Newer, evidence.FixedIn(Title, "16.0.21000.20054"));
    }

    [Fact]
    public async Task ANewLatestBuildDoesNotRevokeVerifiedCumulativeFixes()
    {
        var before = (await RollingRelease("before")).FixedIn(Title, Serviced);
        var after = await RollingRelease("after");
        Assert.True(before.SetEquals([Cve, Other]));
        Assert.True(before.SetEquals(after.FixedIn(Title, Serviced)));
        Assert.Empty(after.FixedIn(Title, "16.0.21000.20033")); // unlisted revision
    }

    [Theory]
    [InlineData("missing-security")]
    [InlineData("wrong-branch")]
    [InlineData("wrong-channel")]
    [InlineData("missing-label")]
    [InlineData("security-label")]
    [InlineData("release-label")]
    [InlineData("notes-label")]
    [InlineData("conflicting-labels")]
    [InlineData("date-mismatch")]
    [InlineData("same-day")]
    [InlineData("preview")]
    [InlineData("withdrawn")]
    [InlineData("repeated")]
    public async Task SupersededMaintenanceBuildNeedsIndependentProofInEveryChannel(string condition) =>
        Assert.Empty((await RollingRelease(condition)).FixedIn(Title, Serviced));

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
    [InlineData("valid", 1)]
    [InlineData("no-history", 0)]
    [InlineData("different-boot", 0)]
    [InlineData("stale", 0)]
    [InlineData("edited", 0)]
    [InlineData("per-user", 0)]
    [InlineData("failed-receipt", 0)]
    [InlineData("missing-proof", 0)]
    [InlineData("other-publisher", 0)]
    [InlineData("conflicting-index", 0)]
    [InlineData("conflicting-query", 0)]
    [Trait("Category", "KevPostgreSql")]
    public async Task AnOriginalOfficeObservationCanCheckABuildButCannotClearAClock(string reason, int checkedApps)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock { Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60) };
        var first = clock.Now.AddDays(-3);
        var at = clock.Now.AddHours(-24).AddMinutes(14);
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        if (reason == "failed-receipt") receipt.Record(at, false);
        else db.Remove(receipt);
        host.RecordDiskEncryption("on", at);
        host.RecordLastBoot(at.AddMinutes(-10), at);
        if (reason != "no-history") History(db, host, at);
        const string name = OfficeKevClientTests.Title;
        const string version = OfficeKevClientTests.Serviced;
        v.ApplyKevEntry(clock.Now.AddMonths(-1), null, false, null, null, "Microsoft", "Office");
        var a = Assess(db, name, version);
        db.CpeMappings.Local.Single().Confirm("microsoft", "365_apps", Kintsugi.Domain.Enums.CpeSuggestionSource.Ai);
        if (reason == "conflicting-query") db.Add(Proven(a, v));
        var app = new InstalledApplication(host.Id, name, version, "O365BusinessRetail - en-gb",
            perUserOnly: reason == "per-user", publisher: reason == "other-publisher" ? "Other" : null);
        db.AddRange(app, Earlier(host, v, first, name));
        db.Entry(app).Property(x => x.CreatedAtUtc).CurrentValue = reason switch
        {
            "different-boot" => at.AddMinutes(-11), "stale" => at.AddDays(-1), _ => at.AddMinutes(-2)
        };
        if (reason == "edited") app.UpdateVersion(version);
        var store = Evidence(clock, v, (_, _) => reason == "conflicting-index" ? true : null);
        var evidence = await OfficeKevClientTests.RollingRelease(reason == "missing-proof" ? "missing-security" : "after", v.CveId);
        store.Publish(store.Current with { Office = evidence, OfficeUtc = clock.Now });
        var reading = await Refresh(db, clock, store);
        Assert.Empty(reading.Findings);
        Assert.Equal(checkedApps, reading.Refresh.Coverage!.AssessedApplications);
        Assert.Equal(1, reading.Refresh.Coverage.HeldFindings);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        if (reason != "valid") return;
        Assert.Equal(0, reading.Refresh.Coverage.UncertainFindings);
        Assert.Equal(at.AddMinutes(-2).AddDays(1), reading.Refresh.ValidUntilUtc);
        Assert.True(reading.Refresh.Coverage.Partial);
        clock.Now += KevExposureRefresh.Interval;
        var expired = await Refresh(db, clock, store);
        Assert.Equal(0, expired.Refresh.Coverage!.AssessedApplications);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
    }

    [Theory]
    [InlineData("business", 1)]
    [InlineData("enterprise", 1)]
    [InlineData("missing-publisher", 0)]
    [InlineData("wrong-publisher", 0)]
    [InlineData("wrong-edition", 0)]
    [InlineData("wrong-language", 0)]
    [InlineData("helper", 0)]
    [InlineData("per-user", 0)]
    [InlineData("preview", 0)]
    [InlineData("reset", 0)]
    [InlineData("conflicting-index", 0)]
    [InlineData("missing-locale", 0)]
    [InlineData("independent-positive", 1)]
    [InlineData("no-decision", 0)]
    public async Task AVerifiedClickToRunInstallationDoesNotNeedOrCreateAMapping(string reason, int checkedApps)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var first = clock.Now.AddDays(-3);
        var name = reason == "enterprise" ? "microsoft 365 apps for enterprise - es-419" : OfficeKevClientTests.Title;
        if (reason == "missing-locale") name = "microsoft 365 apps for business";
        var key = reason switch
        {
            "enterprise" => "O365ProPlusRetail - es-419",
            "missing-locale" => "O365BusinessRetail",
            "wrong-edition" => "O365ProPlusRetail - en-gb",
            "wrong-language" => "O365BusinessRetail - en-us",
            "helper" => "O365BusinessRetail - en-gb helper",
            _ => "O365BusinessRetail - en-gb"
        };
        var publisher = reason switch { "missing-publisher" => null, "wrong-publisher" => "Other", _ => "Microsoft Corporation" };
        db.AddRange(new InstalledApplication(host.Id, name, OfficeKevClientTests.Serviced, key,
            perUserOnly: reason == "per-user", publisher: publisher), Earlier(host, v, first, name));
        if (reason == "reset")
        {
            Assess(db, name, OfficeKevClientTests.Serviced);
            db.CpeMappings.Local.Single().Reset();
        }
        v.ApplyKevEntry(clock.Now.AddMonths(-1), null, false, null, null, "Microsoft", "Office");
        var store = Evidence(clock, v, (product, _) =>
            product.Product == "365_apps" && reason is "conflicting-index" or "independent-positive" ? true : null);
        var evidence = reason is "independent-positive" or "no-decision"
            ? await OfficeKevClientTests.RollingRelease(reason)
            : await OfficeKevClientTests.RollingRelease(reason, v.CveId);
        store.Publish(store.Current with { Office = evidence, OfficeUtc = clock.Now });
        var reading = await Refresh(db, clock, store);
        if (reason == "independent-positive")
        {
            var match = Assert.Single(reading.Findings);
            Assert.Equal("nvd-kev-auto", match.EvidenceSource);
            Assert.Null(Assert.Single(match.Products!).MappingId);
            Assert.Equal(first, match.FoundAt);
        }
        else Assert.Empty(reading.Findings);
        Assert.Equal(checkedApps, reading.Refresh.Coverage!.AssessedApplications);
        Assert.Equal(checkedApps, reading.Refresh.Coverage.AssessedApplicationsWithoutMapping);
        Assert.Equal(0, reading.Refresh.Coverage.ApplicationsWithoutRule);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        if (reason == "reset") Assert.True((await db.CpeMappings.SingleAsync()).ReconfirmationPending);
        else Assert.Empty(await db.CpeMappings.ToListAsync());
    }

    [Theory]
    [InlineData("fixed-before", 0)]
    [InlineData("fixed-after", 1)]
    [InlineData("no-receipt", 1)]
    [InlineData("withdrawn", 1)]
    [InlineData("other-subscription", 1)]
    [Trait("Category", "KevPostgreSql")]
    public async Task ALegacyOfficeFindingClosesOnADroppedSecurityBuildOnlyWithCurrentInventory(string reason, int held)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock { Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60) };
        var first = clock.Now.AddDays(-3);
        const string name = OfficeKevClientTests.Title;
        const string version = OfficeKevClientTests.Retired;
        v.ApplyKevEntry(clock.Now.AddMonths(-1), null, false, null, null, "Microsoft", "Office");
        Assess(db, name, version);
        db.CpeMappings.Local.Single().Confirm("microsoft", "365_apps", Kintsugi.Domain.Enums.CpeSuggestionSource.Manual);
        if (reason == "no-receipt") db.Remove(db.SoftwareInventoryReceipts.Local.Single());
        // The pre-native ledger kept only the title and build, with no evidence source or product list.
        var legacy = HostKevExposure.Create(host.Id, v.CveId, first);
        legacy.Seen(first, name, version);
        db.AddRange(new InstalledApplication(host.Id, name, version, "O365BusinessRetail - en-gb",
            publisher: "Microsoft Corporation"), legacy);
        if (reason == "other-subscription")
        {
            // A consumer subscription on the same host has no Microsoft release evidence.
            const string consumer = "microsoft 365 - en-us";
            Assess(db, consumer, version);
            db.CpeMappings.Local.Single(m => m.SubjectKey == consumer)
                .Confirm("microsoft", "365_apps", Kintsugi.Domain.Enums.CpeSuggestionSource.Manual);
            db.Add(new InstalledApplication(host.Id, consumer, version, "O365HomePremRetail - en-us",
                publisher: "Microsoft Corporation"));
        }
        // NVD names the product without a version, which decides nothing either way.
        var store = Evidence(clock, v, (_, _) => null);
        var office = await OfficeKevClientTests.RetiredRelease(reason == "withdrawn" ? reason : "", v.CveId,
            later: reason == "fixed-after");
        Assert.Equal(reason is "fixed-before" or "no-receipt" or "other-subscription",
            office.FixedIn(name, version).Contains(v.CveId));
        store.Publish(store.Current with { Office = office, OfficeUtc = clock.Now });
        foreach (var _ in new[] { 1, 2 })
        {
            var reading = await Refresh(db, clock, store);
            Assert.Empty(reading.Findings);
            Assert.Equal(held, reading.Refresh.Coverage!.HeldFindings);
            Assert.Equal(held, await db.HostKevExposures.CountAsync());
            Assert.Equal(held, await db.KevDeviceClocks.CountAsync());
            if (held == 0) continue;
            // Held, never republished: the original detection date and its device clock survive.
            var row = await db.HostKevExposures.SingleAsync();
            Assert.Equal(first, row.FirstSeenUtc);
            Assert.Equal(first, row.LastSeenUtc);
            Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        }
    }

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
    [InlineData("rolled-forward", 0)]
    [InlineData("rolled-missing-security", 1)]
    [InlineData("rolled-corrected-date", 1)]
    [InlineData("rolled-duplicate-date", 1)]
    [InlineData("rolled-conflict", 1)]
    [InlineData("rolled-stale", 1)]
    public async Task OfficeFixNeedsCurrentCorroboratedInventoryAndNeverCreatesAnExposure(string reason, int held)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var clock = new Clock();
        const string name = OfficeKevClientTests.Title;
        var rolling = reason.StartsWith("rolled-", StringComparison.Ordinal);
        var version = rolling ? OfficeKevClientTests.Serviced : OfficeKevClientTests.Current;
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
        if (reason is "conflicting-query" or "rolled-conflict") db.Add(Proven(a, v));
        var store = Evidence(clock, v, (product, _) =>
            reason == "conflicting-index" && product.Product == "365_apps" ? true : null);
        var withdrawal = reason is "last-correction" or "last-repeat";
        var office = rolling
            ? await OfficeKevClientTests.RollingRelease(reason["rolled-".Length..], v.CveId)
            : await OfficeKevClientTests.Read(withdrawal ? "" : reason, v.CveId);
        store.Publish(store.Current with
        {
            Office = office, OfficeUtc = reason is "expired-evidence" or "rolled-stale" ? clock.Now.AddHours(-4) : clock.Now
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
        if (reason is "conflicting-query" or "conflicting-index" or "rolled-conflict")
        {
            Assert.Equal(0, result.Refresh.Coverage.AssessedApplications);
            Assert.Equal(1, result.Refresh.Coverage.UncertainFindings);
        }
        Assert.Equal(held, await db.KevDeviceClocks.CountAsync());
        if (held == 1) Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        Assert.True(result.Refresh.Coverage.Partial);
        if (reason is "rolled-corrected-date" or "rolled-duplicate-date")
        {
            Assert.Equal(1, result.Refresh.Coverage.UncertainFindings);
            var restored = await Refresh(db, clock, Evidence(clock, v, (p, _) => p.Product == "365_apps"));
            Assert.Equal(first, Assert.Single(restored.Managed()).FoundAt);
        }
    }
}
