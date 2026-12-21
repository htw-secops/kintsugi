using System.Net;
using System.Net.Http.Json;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kintsugi.Tests.Infrastructure;

public partial class KevExposureRepositoryTests
{
    private sealed class DelayedListing(string cve) : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var query = request.RequestUri!.Query;
            Queries.Add(query);
            var row = query.StartsWith("?hasKev", StringComparison.Ordinal)
                ? RuleFor("CVE-2026-5678", "unused:example")
                : RuleFor(cve, "testvendor:editor");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { totalResults = 1, resultsPerPage = 1, startIndex = 0, vulnerabilities = new[] { row } })
            });
        }
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task HourlyRefreshLooksUpOnlyActiveCisaIdsAndDetectsWithoutDiscoveryOrAnAdministrator()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        db.AddRange(Vulnerability.Create("CVE-2026-9876"), new InstalledApplication(host.Id, "TestVendor Editor", "2.5"));
        await db.SaveChangesAsync();
        var clock = new Clock();
        var handler = new DelayedListing(v.CveId);
        using var http = new HttpClient(handler);
        var store = new KevEvidenceStore();
        store.Publish(store.Current with { OfficeUtc = clock.Now });
        await using var services = new ServiceCollection().AddSingleton(db)
            .AddSingleton<INvdKevClient>(new NvdClient(http, new NvdRateLimiter(), NullLogger<NvdClient>.Instance))
            .BuildServiceProvider();
        using var worker = new KevEvidenceBackgroundService(services.GetRequiredService<IServiceScopeFactory>(),
            store, clock, NullLogger<KevEvidenceBackgroundService>.Instance);
        await worker.RefreshAsync(services, Ct);
        var reading = await Refresh(db, clock, store);
        var match = Assert.Single(reading.Managed());
        Assert.Equal(v.CveId, match.Cve);
        Assert.Equal("nvd-kev-auto", match.EvidenceSource);
        Assert.Null(Assert.Single(match.Products!).MappingId);
        Assert.Empty(await db.CpeMappings.ToListAsync());
        await worker.RefreshAsync(services, Ct);
        Assert.Equal(["?hasKev&resultsPerPage=500&startIndex=0", "?cveIds=" + v.CveId], handler.Queries);
    }

    private sealed class CataloguePage(object[] entries) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("?hasKev&resultsPerPage=500&startIndex=0", request.RequestUri!.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { totalResults = entries.Length, startIndex = 0, vulnerabilities = entries })
            });
        }
    }

    private static object RuleFor(string cve, params string[] names) => RuleBefore(cve, "3.0", names);

    private static object RuleBefore(string cve, string until, params string[] names) =>
        new { cve = new { id = cve, configurations = new[] { new { nodes = new[] { new
        {
            @operator = "OR", cpeMatch = names.Select(n => new
            {
                vulnerable = true, criteria = $"cpe:2.3:a:{n}:*:*:*:*:*:*:*:*", versionEndExcluding = until
            })
        } } } } } };

    private static async Task<KevEvidenceStore> WithApplications(Clock clock, params object[] entries)
    {
        using var http = new HttpClient(new CataloguePage(entries));
        var index = await new NvdClient(http, new NvdRateLimiter(), NullLogger<NvdClient>.Instance).ReadKevAsync(null, Ct);
        var store = new KevEvidenceStore();
        store.Publish(new(index, clock.Now, null, null));
        return store;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "KevPostgreSql")]
    public async Task NewTitlesAndNewAdvisoriesMeetOnTheNextRefreshWithoutAnyMapping(bool installedFirst)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var word = "vendor" + Guid.NewGuid().ToString("N");
        var name = $"{word} Example Tool";
        var app = new InstalledApplication(host.Id, name, "2.9");
        v.ApplyKevEntry(clock.Now.AddDays(-30), null, false, null, null, word, "Example Tool");
        var rules = await WithApplications(clock, RuleFor(v.CveId, $"{word}:example_tool"));
        if (installedFirst) db.Add(app);
        var before = await Refresh(db, clock, installedFirst
            ? await WithApplications(clock, RuleFor("CVE-2026-90002", $"{word}:example_tool"))
            : rules);
        Assert.Empty(before.Findings);
        if (installedFirst)
        {
            Assert.Equal(1, before.Refresh.Coverage!.UnidentifiedApplications);
            Assert.Contains(v.CveId, Assert.Single((await Review(db, clock)).Items).CandidateCves);
        }
        else db.Add(app);

        var found = await Refresh(db, clock, rules);
        var detection = Assert.Single(found.Managed());
        var product = Assert.Single(detection.Products!);
        Assert.Equal("nvd-kev-auto", product.Source);
        Assert.Null(product.MappingId);
        Assert.Equal(found.Refresh.SyncedAtUtc, detection.FoundAt);
        Assert.Equal(1, found.Refresh.Coverage!.ScreenedApplications);
        Assert.Equal(1, found.Refresh.Coverage.AssessedApplicationsWithoutMapping);
        Assert.Equal(0, found.Refresh.Coverage.UnidentifiedApplications);
        Assert.Equal(0, found.Refresh.Coverage.ApplicationsWithoutRule);
        Assert.Empty(await db.CpeMappings.ToListAsync());
        Assert.Empty(await db.CpeAssessments.ToListAsync());

        var outage = await Refresh(db, clock, new KevEvidenceStore());
        Assert.Equal(0, outage.Refresh.Coverage!.ScreenedApplications);
        Assert.Equal(1, outage.Refresh.Coverage.HeldFindings);
        Assert.Equal(detection.FoundAt, Assert.Single((await Refresh(db, clock, rules)).Managed()).FoundAt);
        (await db.InstalledApplications.SingleAsync()).UpdateVersion("3.0");
        var fixedVersion = await Refresh(db, clock, rules);
        Assert.Empty(fixedVersion.Findings);
        Assert.Equal(0, fixedVersion.Refresh.Coverage!.HeldFindings);
        Assert.Equal(1, fixedVersion.Refresh.Coverage.AssessedApplications);
        Assert.Empty(await db.CpeMappings.ToListAsync());
    }

    [Theory]
    [InlineData("TestVendor Editor", "Unknown", true)]
    [InlineData("TestVendor Editor", "  N/A ", true)]
    [InlineData("TestVendor Editor", "NONE", true)]
    [InlineData("TestVendor Editor", "unspecified", true)]
    [InlineData("TestVendor Editor", "Other", false)]
    [InlineData("TestVendor Editor", "Unknown Inc.", false)]
    [InlineData("Editor", "Unknown", false)]
    public async Task InstallerPlaceholdersCannotSupplyOrVetoAVendor(string name, string publisher, bool expected)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        db.Add(new InstalledApplication(host.Id, name, "2.5", publisher: publisher));
        var reading = await Refresh(db, clock, await WithApplications(clock, RuleFor(v.CveId, "testvendor:editor")));
        Assert.Equal(expected ? 1 : 0, reading.Managed().Count());
        Assert.Equal(expected ? 1 : 0, reading.Refresh.Coverage!.AssessedApplicationsWithoutMapping);
        Assert.Empty(await db.CpeMappings.ToListAsync());
    }

    [Theory]
    [InlineData("Example, Inc.", true)]
    [InlineData("Example Software", false)]
    [InlineData("Example Corporation", true)]
    [InlineData("Example Limited", true)]
    [InlineData("Another", false)]
    [InlineData(null, false)]
    [Trait("Category", "KevPostgreSql")]
    public async Task InstallerCanDisambiguateIdenticalNamesButCannotOverrideTheVersion(string? publisher, bool expected)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var rule = RuleFor(v.CveId, "example:editor", "unrelated:editor");
        db.Add(new InstalledApplication(host.Id, "Editor", "1.2", publisher: publisher));
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        receipt.Record(clock.Now, true, additionalVersions: [new("Editor", "4.0", true, "Example")]);
        var reading = await Refresh(db, clock, await WithApplications(clock, rule));
        Assert.Equal(2, reading.Refresh.Coverage!.ScreenedApplications);
        Assert.Equal(expected ? 2 : 1, reading.Refresh.Coverage.AssessedApplicationsWithoutMapping);
        Assert.Equal(expected ? 1 : 0, reading.Managed().Count());
        if (expected)
        {
            var match = Assert.Single(Assert.Single(reading.Managed()).Products!);
            Assert.Null(match.MappingId);
            Assert.Equal("1.2", match.Version);
            Assert.False(match.PerUser);
        }
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task UnrelatedNegativeCannotCloseAnAutomaticFindingWhenItsRuleMovesToAnotherProduct()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        db.Entry(host).Property(h => h.OperatingSystem).CurrentValue = "macOS 15.1";
        db.Entry(host).Property(h => h.OperatingSystemId).CurrentValue = null;
        db.Entry(host).Property(h => h.OperatingSystemVersionId).CurrentValue = null;
        var clock = new Clock();
        var other = Vulnerability.Create("CVE-2026-5678");
        other.ApplyKevEntry(clock.Now.AddDays(-4), null, false, null, null);
        db.AddRange(other, new InstalledApplication(host.Id, "TestVendor Editor", "2.5"));
        var rule = RuleBefore(other.CveId, "2.0", "testvendor:editor");
        var active = await WithApplications(clock, RuleFor(v.CveId, "testvendor:editor"), rule);
        var first = Assert.Single((await Refresh(db, clock, active)).Managed());
        var held = await Refresh(db, clock, await WithApplications(clock, RuleFor(v.CveId, "testvendor:other"), rule));
        Assert.Empty(held.Managed());
        Assert.Equal(1, held.Refresh.Coverage!.HeldFindings);
        Assert.Equal(1, held.Refresh.Coverage.PendingDevices);
        Assert.Equal(first.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        Assert.Equal(first.FoundAt, Assert.Single((await Refresh(db, clock, active)).Managed()).FoundAt);
        (await db.InstalledApplications.SingleAsync()).UpdateVersion("3.0");
        var fixedVersion = await Refresh(db, clock, active);
        Assert.Empty(fixedVersion.Managed());
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
    }

    [Theory]
    [InlineData("Example Editor", null, true)]
    [InlineData("Example Editor 1.2 (x64)", null, true)]
    [InlineData("Example Editor 1.3 (x64)", null, false)]
    [InlineData("Example Editor Beta", null, false)]
    [InlineData("Example Editor extension", null, false)]
    [InlineData("Example Editor", "other.Editor", false)]
    [InlineData("Editor", "example.Editor", true)]
    [InlineData("Editor", "other.Editor", false)]
    [InlineData("Editor", "example.Editor.Beta", false)]
    [InlineData("Editor", null, false)]
    [InlineData("Editor", "unmanaged", false)]
    [InlineData("Editor", "other-host", false)]
    [InlineData("Example Editor", "reset", false)]
    [InlineData("Example Editor", "excluded", false)]
    [InlineData("Example Editor", "ambiguous", false)]
    [InlineData("Example Editor", "bare-collision", false)]
    [InlineData("Example Editor", "invalid", false)]
    [InlineData("Example Editor", "suggestion", true)]
    public async Task ExactVendorOrIndependentPackageEvidenceOnly(string title, string? scenario, bool affected)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        db.Entry(host).Property(h => h.OperatingSystem).CurrentValue = "Windows 11 Pro 24H2 (26100)";
        db.Entry(host).Property(h => h.OperatingSystemId).CurrentValue = null;
        db.Entry(host).Property(h => h.OperatingSystemVersionId).CurrentValue = "26100.1200";
        var clock = new Clock();
        var manager = new InstalledApplication(scenario == "other-host" ? Guid.NewGuid() : host.Id, "winget", "1.0");
        var id = scenario is "unmanaged" or "other-host" ? "example.Editor" : scenario;
        var app = new InstalledApplication(host.Id, title, scenario == "invalid" ? "1.2-beta" : "1.2", id);
        if (scenario == "other-host" || scenario?.Contains('.') == true)
        {
            db.Add(manager);
            app.SetParent(manager.Id);
        }
        db.Add(app);
        if (scenario is "reset" or "excluded" or "suggestion")
        {
            var map = CpeMapping.Discover(CpeSubjectKind.Application, title, title);
            if (scenario == "reset") { map.Confirm("example", "editor", CpeSuggestionSource.Manual); map.Reset(); }
            else if (scenario == "excluded") map.MarkNotApplicable(null);
            else map.Suggest("other", "editor", CpeSuggestionSource.Ai, null);
            db.Add(map);
        }
        var rule = scenario switch
        {
            "ambiguous" => RuleFor(v.CveId, "example:editor", "example:example_editor"),
            "bare-collision" => RuleFor(v.CveId, "example:editor", "other:example_editor"),
            _ => RuleFor(v.CveId, "example:editor")
        };
        var reading = await Refresh(db, clock, await WithApplications(clock, rule));
        Assert.Equal(affected ? 1 : 0, reading.Managed().Count());
        var coverage = reading.Refresh.Coverage!;
        Assert.Equal(coverage.Applications, coverage.ScreenedApplications);
        Assert.Equal(affected ? 1 : 0, coverage.AssessedApplicationsWithoutMapping);
        Assert.All(await db.CpeMappings.ToListAsync(), m => Assert.False(m.IsAssessable));
        if (title == "Editor" && !affected)
            Assert.Contains(v.CveId, Assert.Single((await Review(db, clock)).Items).CandidateCves);
    }
}
