using Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.EntityFrameworkCore;

namespace Kintsugi.Tests.Infrastructure;

public partial class KevExposureRepositoryTests
{
    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task SuggestionsPrioritiseInstalledProductsAndRotateDeclinesWithoutRevisitingRemovedTitles()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var first = new Host("first", "serial-a", "macOS 15.1");
        var second = new Host("second", "serial-b", "macOS 15.2");
        var old = new Host("removed", "serial-c");
        old.RequestRemoval();
        db.AddRange(first, second, old);
        foreach (var name in new[] { "Removed", "Rare", "Popular", "Other" })
            db.Add(CpeMapping.Discover(CpeSubjectKind.Application, name, name));
        db.Add(CpeMapping.Discover(CpeSubjectKind.OperatingSystem, "macos", "macOS"));
        db.AddRange(new InstalledApplication(first.Id, "Popular", "1"),
            new InstalledApplication(second.Id, "POPULAR", "2"), new InstalledApplication(first.Id, "Rare", "3"),
            new InstalledApplication(old.Id, "Removed", "4"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var repo = new VulnerabilityRepository(db);
        var top = await repo.GetMappingsByStatusAsync(CpeMappingStatus.Unmapped, 2, Ct);
        Assert.Equal(["macos", "popular"], top.Select(m => m.SubjectKey).Order().ToArray());
        foreach (var m in top) m.Touch();
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var next = await repo.GetMappingsByStatusAsync(CpeMappingStatus.Unmapped, 25, Ct);
        Assert.Equal(3, next.Count);
        Assert.Equal("rare", next[0].SubjectKey);
        var a = CpeAssessment.Queue(next[0].Id, "3");
        db.AddRange(a, CpeAssessment.Queue(next[1].Id, "4"));
        await db.SaveChangesAsync();
        Assert.Equal(a.Id, Assert.Single(await repo.GetAssessmentsForMappingsAsync([next[0].Id], Ct)).Id);
    }

    [Theory]
    [InlineData("cutepdf writer", "4.0", "cutepdf_writer")]
    [InlineData("microsoft .net runtime - 8.0.4 (x64)", "8.0.4", ".net")]
    [InlineData("microsoft .net runtime (arm64)", "9.0.1", ".net")]
    [InlineData("adobe flash player 32 ppapi", "32.0.0.1", "flash_player")]
    [InlineData("forticlient vpn", "7.2.1.0001", "forticlient_virtual_private_network")]
    [InlineData("notepad++ (64-bit x64)", "8.0.1", "notepad++")]
    [InlineData("microsoft.desktopappinstaller", "1.14.0.1", "app_installer")]
    [InlineData("snagit 2020", "20.1.0", "snagit")]
    [InlineData("msteams", "25000.1000.1000.1000", "teams")]
    [InlineData("ad2f1837.hpsupportassistant", "9.0.0.1", "support_assistant")]
    [InlineData("gpl ghostscript", "9.27", "gpl_ghostscript")]
    [InlineData("snagit 2020", "21.1.0", null)]
    [InlineData("microsoft .net runtime - 8.0.4 (x64)", "8.0.5", null)]
    [InlineData("microsoft .net runtime (x64)", "8.0.5.12001", null)]
    [InlineData("microsoft.net.native.runtime.1.7", "1.7.0", null)]
    [InlineData("adobe flash player 32 npapi", "31.0.0.1", null)]
    [InlineData("cutepdf writer installer", "4.0", null)]
    [InlineData("notepadplusplus", "1.0.0.0", null)]
    [InlineData("winget", "1.14.0", null)]
    [InlineData("msteams", "1.0.0.0", null)]
    [InlineData("adobeacrobatreadercoreapp", "1.0.0.0", null)]
    [InlineData("microsoft.edge.gameassist", "1.0.0.0", null)]
    [InlineData("vcredist140", "14.0.0.1", null)]
    public void ExactWindowsApplicationNamesAndVersionFamiliesOnly(string title, string version, string? product)
    {
        Assert.Equal(product, KevProductIdentity.WindowsComponent(title, version)?.Product);
    }

    private const string Quality = "2025-03 Security Update (KB1234567) (26100.1200)";

    private static KevEvidenceStore BuildRules(Clock clock, Vulnerability v, int fix = 1300) =>
        WindowsStore(clock, v, new(v.CveId,
            [new("windows_11_24h2", "x64", new Version(10, 0, 26100, fix), "KB9999999"),
             new("windows_11_24h2", "arm64", new Version(10, 0, 26100, fix), "KB9999999")], false));

    private static HostUpdateHistoryEntry History(ApplicationDbContext db, Host host, DateTimeOffset at,
        string title = Quality, UpdateHistoryOperation operation = UpdateHistoryOperation.Install,
        UpdateHistoryResult result = UpdateHistoryResult.Succeeded, DateTimeOffset? occurred = null)
    {
        var entry = HostUpdateHistoryEntry.Create(host.Id, occurred ?? at.AddDays(-2),
            Guid.NewGuid().ToString(), title, operation, result, null);
        db.Add(entry);
        db.Entry(entry).Property(e => e.CreatedAtUtc).CurrentValue = at;
        return entry;
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task IndependentHistoryChecksTheBuildOnceAndCannotClearOrRestartADetection()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        db.Remove(db.SoftwareInventoryReceipts.Local.Single());
        var clock = new Clock();
        clock.Now = DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds());
        var at = clock.Now.AddHours(-24).AddMinutes(14);
        host.RecordDiskEncryption("on", at);
        host.RecordLastBoot(at.AddHours(-3), at);
        History(db, host, at.AddMinutes(2));
        History(db, host, at.AddMinutes(2), "Security Intelligence Update (Version 1.400.1000.0)", occurred: at);
        var first = clock.Now.AddDays(-4);
        db.Add(Earlier(host, v, first, "Windows 11 24H2", "msrc"));
        Assess(db, "windows_11_24h2", "10.0.26100.1200", CpeSubjectKind.OperatingSystem);
        var store = BuildRules(clock, v);
        var current = await Refresh(db, clock, store);
        var match = Assert.Single(current.Managed());
        Assert.Equal(first, match.FoundAt);
        Assert.Equal("msrc-history", match.EvidenceSource);
        Assert.True(Assert.Single(match.Products!).OperatingSystem);
        Assert.Null(Assert.Single(match.Products!).MappingId);
        Assert.Equal(at.AddDays(1), current.Refresh.ValidUntilUtc);
        Assert.True(current.Refresh.Coverage!.Partial);
        Assert.Equal(1, current.Refresh.Coverage.HistoryCheckedWindowsBuilds);
        Assert.Equal(1, current.Refresh.Coverage.AssessedOperatingSystems);
        var row = Assert.Single((await Review(db, clock)).Items);
        Assert.Contains("windows_history", row.Reasons);
        Assert.DoesNotContain("missing_os", row.Reasons);
        Assert.Empty(await db.SoftwareInventoryReceipts.ToListAsync());

        (await db.Hosts.SingleAsync()).RecordHeartbeat(HostStatus.Online);
        var negative = await Refresh(db, clock, BuildRules(clock, v, 1100));
        Assert.Empty(negative.Managed());
        Assert.Equal(1, negative.Refresh.Coverage!.HeldFindings);
        Assert.Equal(at.AddDays(1), negative.Refresh.ValidUntilUtc);
        var expired = await Refresh(db, clock, store);
        Assert.Empty(expired.Managed());
        Assert.Equal(0, expired.Refresh.Coverage!.AssessedDevices);
        Assert.Equal(1, expired.Refresh.Coverage.LastKnownOnlyDevices);
        Assert.Equal(1, expired.Refresh.Coverage.LastKnownOperatingSystems);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        var pending = Assert.Single((await Review(db, clock)).Items);
        Assert.Equal(v.CveId, Assert.Single(pending.StoredChecks!.CandidateCves));
        Assert.Contains("missing_os", pending.Reasons);
        Assert.Contains("no_assessment", pending.Reasons);
        Assert.Contains("last_known", pending.Reasons);
        var response = await new GetIntegrationKevFindingsQueryHandler(Repo(db, store), clock).Handle(new(), Ct);
        Assert.False(response.SourceOk);
        Assert.Empty(response.Findings);
        db.Add(Receipt(host));
        var resumed = Assert.Single((await Refresh(db, clock, store)).Managed());
        Assert.Equal("msrc", resumed.EvidenceSource);
        Assert.Equal(first, resumed.FoundAt);
    }

    [Theory]
    [InlineData("current", true)]
    [InlineData("different-boot", false)]
    [InlineData("different-registration", false)]
    [InlineData("conflicting-install", false)]
    public async Task FrameworkOffersRequireTheSameVerifiedLegacyCheckIn(string scenario, bool expected)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        db.Remove(db.SoftwareInventoryReceipts.Local.Single());
        var clock = new Clock();
        var at = clock.Now.AddMinutes(-10);
        host.RecordDiskEncryption("on", at);
        host.RecordLastBoot(at.AddMinutes(-2), at);
        History(db, host, at);
        const string title = "2026-12 .NET Framework Security Update (KB5137282)";
        var offer = scenario switch
        {
            "different-boot" => at.AddMinutes(-5),
            "different-registration" => at - Host.OnlineWindow - TimeSpan.FromMinutes(1),
            _ => at
        };
        db.Add(HostUpdateDownload.Create(host.Id, Guid.NewGuid().ToString(), title, UpdateDownloadState.Ready, null, offer));
        if (scenario == "conflicting-install") History(db, host, at, title);
        var store = WindowsStore(clock, v, new(v.CveId, [], false)
        {
            FrameworkFixes = [new("windows_11_24h2", "KB5137282", new DateOnly(2026, 12, 1))]
        });
        var reading = await Refresh(db, clock, store);
        Assert.Equal(expected ? 1 : 0, reading.Managed().Count());
        Assert.True(reading.Refresh.Coverage!.Partial);
        if (expected)
        {
            var product = Assert.Single(Assert.Single(reading.Managed()).Products!);
            Assert.Equal("msrc-framework", product.Source);
            Assert.Null(product.MappingId);
            Assert.False(product.OperatingSystem);
        }
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("future-month")]
    [InlineData("partial")]
    [InlineData("uninstalled")]
    [InlineData("same-time")]
    [InlineData("later-build")]
    [InlineData("no-boot")]
    [InlineData("no-registration")]
    [InlineData("future-registration")]
    [InlineData("old-registration")]
    [InlineData("before-reboot")]
    [InlineData("other-revision")]
    [InlineData("bad-title")]
    [InlineData("replaced-os")]
    [InlineData("future-history")]
    [InlineData("stale-history")]
    [InlineData("different-host")]
    public async Task RegistrationOrAnUpdateTitleAloneCannotDateTheWindowsRevision(string reason)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var at = clock.Now.AddMinutes(-10);
        if (reason == "replaced-os") db.SoftwareInventoryReceipts.Local.Single().RecordOperatingSystem(null, true);
        else db.Remove(db.SoftwareInventoryReceipts.Local.Single());
        host.RecordHeartbeat(HostStatus.Online);
        if (reason != "no-registration")
            host.RecordDiskEncryption("on", at.AddHours(reason switch { "future-registration" => 1, "old-registration" => -25, _ => 0 }));
        if (reason != "no-boot") host.RecordLastBoot(at.AddHours(reason == "before-reboot" ? -72 : -1), at);
        var target = reason == "different-host" ? new Host("other", "temp") : host;
        var time = at.AddHours(reason switch { "future-history" => 1, "stale-history" => -25, _ => 0 });
        History(db, target, time, reason switch
        {
            "bad-title" => Quality + " helper",
            "future-month" => Quality.Replace("2025-03", "2099-01"),
            "other-revision" => Quality.Replace("1200", "1201"),
            _ => Quality
        }, result: reason switch
        {
            "failed" => UpdateHistoryResult.Failed,
            "partial" => UpdateHistoryResult.SucceededWithErrors,
            _ => UpdateHistoryResult.Succeeded
        });
        if (reason is "later-build" or "same-time" or "uninstalled")
            History(db, host, time, Quality.Replace("1200", "1202"), reason == "uninstalled" ?
                UpdateHistoryOperation.Uninstall : UpdateHistoryOperation.Install,
                occurred: reason == "same-time" ? at.AddDays(-2) : at.AddHours(-2));
        var current = await Refresh(db, clock, BuildRules(clock, v));
        Assert.Empty(current.Managed());
        Assert.Equal(0, current.Refresh.Coverage!.AssessedOperatingSystems);
        Assert.Equal(0, current.Refresh.Coverage.HistoryCheckedWindowsBuilds);
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task StoredVersionsAreRecheckedWithoutTouchingLiveFindingsOrSharingDeviceCounts()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var at = clock.Now.AddDays(-4);
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        receipt.RecordOperatingSystem(at);
        receipt.Record(at, true, PackageScan.Complete);
        var browser = new InstalledApplication(host.Id, "Google Chrome", "1");
        db.Add(browser);
        db.Entry(browser).Property(a => a.CreatedAtUtc).CurrentValue = at;
        var package = PackageAssessment.Queue("Debian:12", "openssl", "1.0-1");
        package.RecordAssessment(1, 1);
        var installed = new InstalledPackage(host.Id, "openssl", package.Version, "dpkg");
        db.AddRange(package, installed, PackageVulnerabilityMatch.Create(package.Id, v.Id));
        db.Entry(installed).Property(p => p.CreatedAtUtc).CurrentValue = at;
        var store = Evidence(clock, v, (p, _) => p.Product == "chrome");
        var offline = await Refresh(db, clock, store);
        Assert.Empty(offline.Findings);
        Assert.False(offline.IsCurrent(clock.Now));
        var coverage = offline.Refresh.Coverage!;
        Assert.Equal(0, coverage.AssessedDevices);
        Assert.Equal(0, coverage.AssessedApplications);
        Assert.Equal(0, coverage.AssessedPackages);
        Assert.Equal(1, coverage.LastKnownOnlyDevices);
        Assert.Equal(1, coverage.LastKnownApplications);
        Assert.Equal(1, coverage.LastKnownPackages);
        var row = Assert.Single((await Review(db, clock)).Items);
        Assert.Equal(v.CveId, Assert.Single(row.StoredChecks!.CandidateCves));
        Assert.Equal(v.CveId, Assert.Single(row.CandidateCves));
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());

        var live = new Host("replacement", "SERIAL-1", "macOS 15.1");
        db.AddRange(live, Receipt(live), new InstalledApplication(live.Id, "Google Chrome", "1"));
        var recovered = await Refresh(db, clock, store);
        Assert.Equal(1, recovered.Refresh.Coverage!.AssessedDevices);
        Assert.Equal(0, recovered.Refresh.Coverage.LastKnownOnlyDevices);
        Assert.Equal(live.Id, Assert.Single(recovered.Managed()).HostId);
        var combined = Assert.Single((await Review(db, clock)).Items);
        Assert.DoesNotContain("no_assessment", combined.Reasons);
        Assert.Empty(combined.CandidateCves);
        Assert.Empty(combined.StoredChecks!.CandidateCves);
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("wrong-release")]
    [InlineData("old-package")]
    [InlineData("future-package")]
    [InlineData("base-only")]
    [InlineData("mixed-release")]
    [InlineData("missing-registration")]
    [InlineData("mixed-source")]
    [InlineData("failed")]
    [InlineData("reset")]
    [Trait("Category", "KevPostgreSql")]
    public async Task UbuntuPackageEvidenceRequiresIndependentMatchingReleaseAndFreshVersions(string scenario)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        var clock = new Clock();
        clock.Now = DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds());
        var at = clock.Now.AddHours(-12);
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        if (scenario == "failed") receipt.Record(clock.Now, true, PackageScan.Incomplete);
        else if (scenario == "reset") receipt.RecordOperatingSystem(clock.Now, true);
        else db.Remove(receipt);
        db.Entry(host).Property(h => h.OperatingSystem).CurrentValue = "Ubuntu 24.04.1 LTS (Linux)";
        db.Entry(host).Property(h => h.OperatingSystemId).CurrentValue = "ubuntu";
        db.Entry(host).Property(h => h.OperatingSystemVersionId).CurrentValue = "24.04";
        if (scenario != "missing-registration") host.RecordDiskEncryption("on", at.AddHours(1));
        void Add(string name, string version, DateTimeOffset time, string source = "dpkg")
        {
            var item = new InstalledPackage(host.Id, name, version, source);
            db.Add(item);
            db.Entry(item).Property(p => p.CreatedAtUtc).CurrentValue = time;
        }
        Add("base-files", "13ubuntu10.1", at.AddHours(scenario switch { "old-package" => -13, "future-package" => 15, _ => 0 }));
        if (scenario != "base-only")
        {
            Add("distro-info-data", "0.60-0ubuntu0.24.04.1", at);
            Add("ubuntu-release-upgrader", scenario == "wrong-release" ? "1:22.04.1" : "1:24.04.3", at);
        }
        if (scenario == "mixed-release") Add("ubuntu-release-upgrader", "1:22.04.1", at);
        Add("openssl", "3.0.0-1", at.AddHours(2), scenario == "mixed-source" ? "rpm" : "dpkg");
        var a = PackageAssessment.Queue("Ubuntu:24.04", "openssl", "3.0.0-1");
        a.RecordAssessment(1, 1);
        var first = clock.Now.AddDays(-3);
        db.AddRange(a, PackageVulnerabilityMatch.Create(a.Id, v.Id), Earlier(host, v, first, "openssl", "osv"));
        var reading = await Refresh(db, clock, Evidence(clock, v, (_, _) => false));
        Assert.True(reading.Refresh.Coverage!.Partial);
        Assert.Equal(0, reading.Refresh.Coverage.AssessedPackages);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        if (scenario == "fresh")
        {
            var finding = Assert.Single(reading.Managed());
            Assert.Equal("osv-observed", finding.EvidenceSource);
            Assert.Equal(first, finding.FoundAt);
            Assert.Equal(1, reading.Refresh.Coverage.ObservedPackages);
            Assert.Equal(0, reading.Refresh.Coverage.LastKnownPackages);
            Assert.Null(Assert.Single(finding.Products!).MappingId);
            Assert.Contains("observed_packages", Assert.Single((await Review(db, clock)).Items).Reasons);
            db.Remove(await db.InstalledPackages.SingleAsync(p => p.Name == "openssl"));
            reading = await Refresh(db, clock, Evidence(clock, v, (_, _) => false));
        }
        Assert.Empty(reading.Managed());
        Assert.Equal(0, reading.Refresh.Coverage!.ObservedPackages);
        if (scenario is "wrong-release" or "mixed-release" or "base-only" or "mixed-source")
        {
            Assert.Equal(0, reading.Refresh.Coverage.LastKnownPackages);
            Assert.Null(Assert.Single((await Review(db, clock)).Items).StoredChecks);
        }
        Assert.Equal(1, reading.Refresh.Coverage.HeldFindings);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "KevPostgreSql")]
    public async Task FailedScansOnlyRetainCandidatesFromTheLastAttestedPackageRows(bool replaced)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var item = new InstalledPackage(host.Id, "example", "1", "dpkg");
        var assessment = PackageAssessment.Queue("Debian:12", item.Name, item.Version);
        assessment.RecordFailure("another advisory is unresolved", [v.CveId]);
        db.AddRange(item, assessment);
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        receipt.Record(clock.Now.AddSeconds(-20), true, PackageScan.Complete);
        if (replaced) receipt.Record(clock.Now.AddSeconds(-15), true, PackageScan.Legacy);
        var store = Evidence(clock, v, (_, _) => false);
        for (var attempt = 0; attempt < 2; ++attempt)
        {
            receipt.Record(clock.Now, true, PackageScan.Incomplete);
            var reading = await Refresh(db, clock, store);
            Assert.Empty(reading.Managed());
            Assert.Equal(0, reading.Refresh.Coverage!.LastKnownOnlyDevices);
            Assert.Equal(0, reading.Refresh.Coverage.LastKnownPackages);
            Assert.Empty(await db.KevDeviceClocks.ToListAsync());
            var row = Assert.Single((await Review(db, clock)).Items);
            if (replaced)
            {
                Assert.Null(row.StoredChecks);
                Assert.Empty(row.CandidateCves);
            }
            else
            {
                Assert.Contains("last_known", row.Reasons);
                Assert.Equal(v.CveId, Assert.Single(row.StoredChecks!.CandidateCves));
                Assert.Equal(0, row.StoredChecks.Packages);
            }
            receipt = await db.SoftwareInventoryReceipts.SingleAsync();
        }
        receipt.Record(clock.Now, true, PackageScan.Complete);
        Assert.Equal(v.CveId, Assert.Single((await Refresh(db, clock, store)).Managed()).Cve);
    }
}
