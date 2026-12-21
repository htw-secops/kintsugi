using Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.Vulnerabilities.Queries.GetKevCoverageGaps;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.EntityFrameworkCore;

namespace Kintsugi.Tests.Infrastructure;

public partial class KevExposureRepositoryTests
{
    private static void WindowsHost(ApplicationDbContext db, Host host, string revision = "26100.1200")
    {
        db.Entry(host).Property(h => h.OperatingSystem).CurrentValue = "Windows 11 Pro 24H2 (26100)";
        db.Entry(host).Property(h => h.OperatingSystemId).CurrentValue = null;
        db.Entry(host).Property(h => h.OperatingSystemVersionId).CurrentValue = revision;
    }

    private static Task<KevCoverageGaps> Review(ApplicationDbContext db, Clock clock) =>
        new GetKevCoverageGapsQueryHandler(new KevCoverageGapReader(db), clock).Handle(new(), Ct);

    private static KevEvidenceStore WindowsStore(Clock clock, Vulnerability v, WindowsKevAdvisory advisory)
    {
        v.ApplyKevEntry(clock.Now.AddDays(-5), null, false, null, null, "Microsoft", ".NET Framework");
        var store = new KevEvidenceStore();
        store.Publish(new(new AdvisoryIndex(v.CveId, (_, _) => false), clock.Now,
            new WindowsKevEvidence([v.CveId], [advisory]), clock.Now));
        return store;
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task ConcurrentRegistrationCannotMixTheIisVerdictWithAnotherCheckIn()
    {
        var options = RunPostgreSql ? PostgreSqlOptions().Options :
            new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var first = new ApplicationDbContext(options);
        if (RunPostgreSql) await first.Database.MigrateAsync();
        var (host, _) = Seed(first);
        WindowsHost(first, host);
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        first.SoftwareInventoryReceipts.Local.Single().RecordOperatingSystem(now, iisWebServerInstalled: true);
        await first.SaveChangesAsync();

        await using var second = new ApplicationDbContext(options);
        await new HostRepository(first).RecordOperatingSystemAsync(host.Id, now.AddMinutes(1), false, false, Ct);
        await new HostRepository(second).RecordOperatingSystemAsync(host.Id, now.AddMinutes(2), false, true, Ct);
        await first.SaveChangesAsync();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(Ct));
        var saved = await first.SoftwareInventoryReceipts.AsNoTracking().SingleAsync();
        Assert.True(saved.HasCurrentRegistration());
        Assert.False(saved.IisWebServerInstalled);
        Assert.Equal(now.AddMinutes(1), saved.OperatingSystemUtc);
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task EarlierWriterCannotRefreshIisByAdvancingOnlyTheOperatingSystemTime()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var store = WindowsStore(clock, v, new(v.CveId,
            [new("windows_11_24h2", "x64", new Version(10, 0, 26100, 1300), "KB1122334"),
             new("windows_11_24h2", "arm64", new Version(10, 0, 26100, 1300), "KB1122334")], true) { IisOnly = true });
        db.SoftwareInventoryReceipts.Local.Single().RecordOperatingSystem(clock.Now, iisWebServerInstalled: true);
        var first = Assert.Single((await Refresh(db, clock, store)).Managed());
        var receipt = await db.SoftwareInventoryReceipts.SingleAsync();
        db.Entry(receipt).Property(r => r.OperatingSystemUtc).CurrentValue = clock.Now;
        var held = await Refresh(db, clock, store);
        Assert.Empty(held.Managed());
        Assert.Equal(1, held.Refresh.Coverage!.HeldFindings);
        Assert.Contains("windows_component", Assert.Single((await Review(db, clock)).Items).Reasons);
        (await db.SoftwareInventoryReceipts.SingleAsync()).RecordOperatingSystem(clock.Now, iisWebServerInstalled: true);
        Assert.Equal(first.FoundAt, Assert.Single((await Refresh(db, clock, store)).Managed()).FoundAt);
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task AnExpiringEmptyProfileCannotSuppressAnotherProfilesRecentVersion()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var oldest = clock.Now.AddHours(-24).AddMinutes(2);
        var recent = clock.Now.AddHours(-1);
        var store = Evidence(clock, v, (p, version) => p.Product == "chrome" && version == "1");
        db.SoftwareInventoryReceipts.Local.Single().Record(clock.Now, true, allUserProfilesScanned: false,
            recentProfiles: new("26100.1200", oldest, true,
                [new("Google Chrome", "1", recent), new("Google Chrome", "2", oldest)]));
        var result = await Refresh(db, clock, store);
        var product = Assert.Single(Assert.Single(result.Managed()).Products!);
        Assert.True(product.PerUser);
        Assert.Null(product.MappingId);
        Assert.Equal("1", product.Version);
        Assert.Equal(1, result.Refresh.Coverage!.Applications);
        Assert.Contains("missing_profiles", Assert.Single((await Review(db, clock)).Items).Reasons);
        Assert.True(result.IsCurrent(clock.Now));
        Assert.Single((await Refresh(db, clock, store)).Managed());
        // A server unaware of profile history replaces the live list and advances
        // ApplicationsUtc alone. The old JSON is no longer attached to this report.
        var receipt = await db.SoftwareInventoryReceipts.SingleAsync();
        db.Entry(receipt).Property(r => r.ApplicationsUtc).CurrentValue = clock.Now;
        var expired = await Refresh(db, clock, store);
        Assert.Empty(expired.Managed());
        Assert.Equal(1, expired.Refresh.Coverage!.HeldFindings);
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task SignedOutUserEvidenceKeepsItsOriginalAgeAndCannotBeUsedForClosureOrPatching()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        clock.Now = DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds());
        var first = clock.Now.AddDays(-3);
        var observed = clock.Now.AddDays(-1).AddMinutes(13);
        var store = Evidence(clock, v, (p, version) => p.Product == "chrome" && version == "1");
        db.Add(Earlier(host, v, first, "Google Chrome"));
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        var recent = new RecentUserProfileInventory("26100.1200", observed, true, [new("Google Chrome", "1")]);
        receipt.Record(clock.Now, true, allUserProfilesScanned: false, recentProfiles: recent);
        var reading = await Refresh(db, clock, store);
        var detection = Assert.Single(reading.Managed());
        var proof = Assert.Single(detection.Products!);
        Assert.True(proof.PerUser);
        Assert.Null(proof.MappingId);
        Assert.Equal("nvd-kev-profile", proof.Source);
        Assert.Equal(first, detection.FoundAt);
        Assert.Equal(observed.AddDays(1), reading.Refresh.ValidUntilUtc);
        Assert.True(reading.Refresh.Coverage!.Partial);
        Assert.Contains("recent_profiles", Assert.Single((await Review(db, clock)).Items).Reasons);

        // Repeating the same report must not extend its original deadline.
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, allUserProfilesScanned: false, recentProfiles: recent);
        Assert.Equal(observed.AddDays(1), (await Refresh(db, clock, store)).Refresh.ValidUntilUtc);
        var expired = await Refresh(db, clock, store);
        Assert.Empty(expired.Managed());
        Assert.False(expired.IsCurrent(clock.Now));
        Assert.Equal(1, expired.Refresh.Coverage!.HeldFindings);
        var gaps = await Review(db, clock);
        Assert.True(gaps.Available);
        var item = Assert.Single(gaps.Items);
        Assert.Contains("missing_profiles", item.Reasons);
        Assert.Contains("held", item.Reasons);
        Assert.Equal(v.CveId, Assert.Single(item.CandidateCves));
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        Assert.Empty(await db.InstalledApplications.ToListAsync());
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, allUserProfilesScanned: true);
        Assert.Null((await db.SoftwareInventoryReceipts.SingleAsync()).RecentProfilesJson);
    }

    [Theory]
    [InlineData("changed-build")]
    [InlineData("missing-os")]
    [InlineData("future")]
    [InlineData("failed")]
    [InlineData("live-only")]
    [InlineData("missing")]
    public async Task InvalidatedProfileHistoryIsNeverUsed(string scenario)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        receipt.Record(clock.Now, true, allUserProfilesScanned: false,
            recentProfiles: new(scenario == "changed-build" ? "26100.1201" : "26100.1200",
                clock.Now.AddMinutes(scenario == "future" ? 1 : -1), true, [new("Google Chrome", "1")]));
        if (scenario == "missing-os") receipt.RecordOperatingSystem(null);
        if (scenario is "failed" or "live-only" or "missing")
            receipt.Record(clock.Now, scenario != "failed", allUserProfilesScanned: scenario == "live-only");
        var reading = await Refresh(db, clock, Evidence(clock, v, (_, _) => true));
        Assert.Empty(reading.Managed());
        Assert.Equal(0, reading.Refresh.Coverage!.Applications);
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task FrameworkOfferRequiresExactEvidenceAndNeverBecomesAnOsPatchOrAFalseClosure()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        clock.Now = DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds());
        var store = WindowsStore(clock, v, new(v.CveId, [], false)
        {
            FrameworkFixes = [new("windows_11_24h2", "KB5137282", new DateOnly(2026, 12, 1))]
        });
        const string title = "2026-12 .NET Framework Security Update (KB5137282)";
        var update = Guid.NewGuid().ToString();
        var at = clock.Now.AddMinutes(-1);
        db.Add(HostUpdateDownload.Create(host.Id, update, title, UpdateDownloadState.Ready, null, at));
        var reading = await Refresh(db, clock, store);
        var current = Assert.Single(reading.Managed());
        Assert.Equal("KB5137282", current.Kb);
        Assert.Equal("msrc-framework", current.EvidenceSource);
        Assert.Null(current.FixedVersion);
        var proof = Assert.Single(current.Products!);
        Assert.Null(proof.MappingId);
        Assert.False(proof.OperatingSystem);
        var response = await new GetIntegrationKevFindingsQueryHandler(Repo(db, store), clock).Handle(new(), Ct);
        Assert.True(response.Partial);
        Assert.Null(Assert.Single(response.Findings).InstalledVersion);
        Assert.Empty(Assert.Single((await Review(db, clock)).Items).CandidateCves);
        // A conflicting installation on the same KB, with a different update identity.
        db.Add(HostUpdateHistoryEntry.Create(host.Id, clock.Now, Guid.NewGuid().ToString(), title,
            UpdateHistoryOperation.Install, UpdateHistoryResult.Succeeded, null));
        var conflicted = await Refresh(db, clock, store);
        Assert.Empty(conflicted.Managed());
        Assert.Equal(1, conflicted.Refresh.Coverage!.HeldFindings);
        db.Remove(await db.HostUpdateDownloads.SingleAsync());
        WindowsHost(db, await db.Hosts.SingleAsync(), "26100.9999");
        var disappeared = await Refresh(db, clock, store);
        Assert.Empty(disappeared.Managed());
        Assert.Equal(1, disappeared.Refresh.Coverage!.HeldFindings);
        Assert.Equal(current.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
    }

    [Theory]
    [InlineData("no-registration")]
    [InlineData("future")]
    [InlineData("stale")]
    [InlineData("wrong-release")]
    [InlineData("malformed")]
    [InlineData("wrong-vendor")]
    public async Task InconclusiveOffersCannotCountAsCurrentFrameworkFindings(string reason)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var store = WindowsStore(clock, v, new(v.CveId, [], false)
        {
            FrameworkFixes = [new(reason == "wrong-release" ? "windows_11_25h2" : "windows_11_24h2",
                "KB5137282", new DateOnly(2026, 12, 1))]
        });
        if (reason == "no-registration") db.Remove(db.SoftwareInventoryReceipts.Local.Single());
        if (reason == "wrong-vendor") v.ApplyKevEntry(clock.Now, null, false, null, null, "Other");
        var at = clock.Now.AddHours(reason switch { "future" => 1, "stale" => -25, _ => -1 });
        db.Add(HostUpdateDownload.Create(host.Id, reason == "malformed" ? "bad" : Guid.NewGuid().ToString(),
            "2026-12 .NET Framework Security Update (KB5137282)", UpdateDownloadState.Ready, null, at));
        var reading = await Refresh(db, clock, store);
        Assert.Empty(reading.Managed());
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
        if (reason == "no-registration")
            Assert.Contains(v.CveId, Assert.Single((await Review(db, clock)).Items).CandidateCves);
    }

    [Theory]
    [InlineData("release", "windows_release")]
    [InlineData("channel", "servicing_channel")]
    [InlineData("offer", "framework_evidence")]
    [InlineData("build", "unverified_version")]
    [InlineData("missing", "pending_advisories")]
    public async Task DeviceEvidenceGapsAreSeparateFromMissingAdvisories(string scenario, string expected)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var subject = scenario == "release" ? "windows_11_25h2" : "windows_11_24h2";
        var fixedBuild = new Version(10, 0, scenario == "build" ? 26200 : 26100, 1300);
        var advisory = new WindowsKevAdvisory(v.CveId,
            [new(subject, "x64", fixedBuild, "KB1122334"), new(subject, "arm64", fixedBuild, "KB1122334")], false);
        advisory = scenario switch
        {
            "channel" => advisory with { Products = [advisory.Products[0]] },
            "offer" => advisory with { Products = [], FrameworkFixes = [new(subject, "KB5137282", new DateOnly(2026, 12, 1))] },
            "missing" => advisory with { Products = default },
            _ => advisory
        };
        var reading = await Refresh(db, clock, WindowsStore(clock, v, advisory));
        Assert.Empty(reading.Managed());
        Assert.True(reading.Refresh.Coverage!.Partial);
        Assert.Equal(scenario == "missing" ? 1 : 0, reading.Refresh.Coverage.UnresolvedAdvisories);
        var gap = Assert.Single((await Review(db, clock)).Items);
        Assert.Contains(expected, gap.Reasons);
        Assert.Empty(gap.CandidateCves);
    }

    [Fact]
    public async Task SameBuildOnFourHostsRequiresSeparateIisProofAndAnUnobservedBuildIsARescanOnly()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var store = WindowsStore(clock, v, new(v.CveId,
            [new("windows_11_24h2", "x64", new Version(10, 0, 26100, 1300), "KB1122334"),
             new("windows_11_24h2", "arm64", new Version(10, 0, 26100, 1300), "KB1122334")], true) { IisOnly = true });
        db.SoftwareInventoryReceipts.Local.Single().RecordOperatingSystem(clock.Now, iisWebServerInstalled: true);
        foreach (var state in new bool?[] { false, null })
        {
            var other = new Host("name-" + state, "serial-" + state, "Windows 11 Pro 24H2 (26100)", operatingSystemVersionId: "26100.1200");
            var receipt = Receipt(other);
            receipt.RecordOperatingSystem(clock.Now, iisWebServerInstalled: state);
            db.AddRange(other, receipt);
        }
        var offline = new Host("offline", "pending", "Windows 11 Pro 24H2 (26100)", operatingSystemVersionId: "26100.1200");
        db.Add(offline);
        var reading = await Refresh(db, clock, store);
        var detection = Assert.Single(reading.Managed());
        Assert.Equal(host.Id, detection.HostId);
        Assert.Null(Assert.Single(detection.Products!).MappingId);
        Assert.Equal(1, reading.Refresh.Coverage!.AssessedOperatingSystems);
        Assert.Equal(0, reading.Refresh.Coverage.UnresolvedAdvisories);
        var review = await Review(db, clock);
        // An unknown IIS state stays an optional-component question. A definite "not installed"
        // is shown as a vulnerable build without the component, never as a clean host.
        Assert.Equal(1, review.Items.Count(g => g.Reasons.Contains("windows_component")));
        var absent = Assert.Single(review.Items, g => g.Reasons.Contains("component_absent"));
        Assert.Contains(v.CveId, absent.CandidateCves);

        store = WindowsStore(clock, v, new(v.CveId,
            [new("windows_11_24h2", "x64", new Version(10, 0, 26100, 1300), "KB1122334"),
             new("windows_11_24h2", "arm64", new Version(10, 0, 26100, 1300), "KB1122334")], false));
        var osReading = await Refresh(db, clock, store);
        Assert.Equal(3, osReading.Managed().Count());
        var gap = (await Review(db, clock)).Items.Single(g => g.HostId == offline.Id);
        Assert.Contains("unverified_version", gap.Reasons);
        Assert.Equal(v.CveId, Assert.Single(gap.CandidateCves));
        Assert.DoesNotContain(await db.HostKevExposures.ToListAsync(), e => e.HostId == offline.Id);
    }
}
