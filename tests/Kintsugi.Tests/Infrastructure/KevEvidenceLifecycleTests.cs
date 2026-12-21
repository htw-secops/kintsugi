using System.Text.Json;
using Kintsugi.Application.Common.Interfaces;
using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;
using Kintsugi.Application.Autonomy.Commands.RecordKevBacklogSnapshot;
using Kintsugi.Application.Autonomy.Commands.RecordKevExposures;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.Tests.Infrastructure;

public partial class KevExposureRepositoryTests
{
    private static KevEvidenceStore Evidence(Clock clock, Vulnerability v, Func<KevProduct, string, bool?> applies)
    {
        var store = new KevEvidenceStore();
        store.Publish(new(new AdvisoryIndex(v.CveId, applies), clock.Now, null, null));
        return store;
    }

    private static async Task<KevReading> Refresh(ApplicationDbContext db, Clock clock, KevEvidenceStore store)
    {
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var repo = Repo(db, store);
        Assert.NotNull(await new RecordKevExposuresCommandHandler(repo, db, clock).Handle(new(), Ct));
        var reading = await repo.ReadAsync(Ct);
        Assert.NotNull(reading);
        clock.Now += KevExposureRefresh.Interval;
        return reading;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "KevPostgreSql")]
    public async Task AssessmentSwitchPreservesBothDailyPointsAndReplacesOnlyAnOlderMarker(bool previousFirst)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        var clock = new Clock { Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60) };
        var now = clock.Now;
        if (now.TimeOfDay < TimeSpan.FromSeconds(2)) now = clock.Now = now.AddSeconds(2);
        var day = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var last = now.AddSeconds(-1);
        var first = now.AddDays(-4);
        var v2 = new KevCoverage { AssessmentVersion = "native-advisories-v2" };
        var stamp = new KevExposureRefresh();
        stamp.Record(last, last, 1, v2);
        var exposure = Earlier(host, v, first, "Google Chrome");
        exposure.Seen(last, "Google Chrome", "1.2", evidenceSource: "nvd-kev");
        db.AddRange(stamp, exposure, new InstalledApplication(host.Id, "Google Chrome", "1.2"));
        async Task WritePreviousAsync()
        {
            var previous = KevBacklogSnapshot.Record(day, 17, 15, 2, 0, 0, null, 0, v2, last);
            db.Add(previous);
            db.Entry(previous).Property(p => p.Basis).CurrentValue = KevBacklogSnapshot.NativeBasis;
            await db.SaveChangesAsync();
        }
        if (previousFirst) await WritePreviousAsync();
        else await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var repo = Repo(db, Evidence(clock, v, (product, _) => product.Product == "chrome"));
        var feed = new GetIntegrationKevFindingsQueryHandler(repo, clock);
        var snapshots = new KevBacklogSnapshotRepository(db);
        var write = new RecordKevBacklogSnapshotCommandHandler(snapshots, repo, db, clock);
        var record = new RecordKevExposuresCommandHandler(repo, db, clock);
        Assert.False((await feed.Handle(new(), Ct)).SourceOk);
        Assert.False(await snapshots.ExistsForDateAsync(now, Ct));
        Assert.False(await write.Handle(new(), Ct));
        clock.Now = last.AddSeconds(-1);
        Assert.Null(await record.Handle(new(), Ct));
        clock.Now = last.AddTicks(1); // The same database microsecond cannot identify a new generation.
        Assert.Null(await record.Handle(new(), Ct));
        clock.Now = now;
        Assert.Equal(now, await record.Handle(new(), Ct));
        var current = await feed.Handle(new(), Ct);
        Assert.True(current.SourceOk);
        Assert.Equal(KevCoverage.Version, current.AssessmentVersion);
        Assert.Equal(first, Assert.Single(current.Findings).FoundAt);
        Assert.True(await write.Handle(new(), Ct));
        if (!previousFirst) await WritePreviousAsync();
        db.ChangeTracker.Clear();
        clock.Now = now.AddSeconds(1);
        Assert.Null(await record.Handle(new(), Ct));
        Assert.False(await write.Handle(new(), Ct));
        Assert.Equal(2, await db.KevBacklogSnapshots.CountAsync());
        var restored = await db.KevBacklogSnapshots.SingleAsync(p => p.Basis == KevBacklogSnapshot.NativeBasis);
        Assert.Equal(17, restored.DevicesOpen);
        Assert.Equal(last, restored.SourceSyncedAtUtc);
        var point = Assert.Single(await snapshots.GetSinceAsync(day, Ct));
        Assert.Equal(KevBacklogSnapshot.CurrentSeries, point.Basis);
        Assert.Equal(now, point.SourceSyncedAtUtc);
        Assert.Equal(1, point.DevicesOverdue);
        Assert.Equal(KevCoverage.Version, point.Coverage!.AssessmentVersion);
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task DeviceClockSurvivesOverlappingRegistrationsAndCascadeUntilProvenClosure()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (old, v) = Seed(db);
        var recent = new Host("new", "SERIAL-1", "macOS 15.0");
        var clock = new Clock();
        var first = DateTimeOffset.FromUnixTimeSeconds(clock.Now.AddHours(-72).ToUnixTimeSeconds());
        const string browser = "Google Chrome";
        db.AddRange(recent, Receipt(recent), new InstalledApplication(old.Id, browser, "1"),
            new InstalledApplication(recent.Id, browser, "1"), Earlier(old, v, first, browser),
            Earlier(recent, v, clock.Now.AddHours(-1), browser));
        var vulnerable = true;
        var store = Evidence(clock, v, (p, _) => p.Product == "chrome" && vulnerable);

        var overlap = await Refresh(db, clock, store);
        Assert.Equal(2, overlap.Findings.Count);
        Assert.Equal(first, Assert.Single(overlap.Managed()).FoundAt);
        Assert.Equal(1, overlap.Refresh.Coverage!.ManagedDevices);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        db.Remove(await db.Hosts.SingleAsync(h => h.Id == old.Id));
        var remaining = await Refresh(db, clock, store);
        Assert.Equal(first, Assert.Single(remaining.Findings).FoundAt);
        Assert.Equal(first, Assert.Single(remaining.Managed()).FoundAt);

        // No overlapping host row is necessary on the next re-enrollment.
        db.Remove(await db.Hosts.SingleAsync(h => h.Id == recent.Id));
        var other = new Host("different", "S-2", "macOS 15.0");
        db.AddRange(other, Receipt(other));
        await Refresh(db, clock, store);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        var again = new Host("reinstalled", "serial-1", "macOS 15.0");
        db.AddRange(again, Receipt(again), new InstalledApplication(again.Id, browser, "1"));
        Assert.Equal(first, Assert.Single((await Refresh(db, clock, store)).Managed()).FoundAt);

        vulnerable = false;
        var cleared = await Refresh(db, clock, store);
        Assert.Empty(cleared.Findings);
        Assert.False(cleared.Refresh.Coverage!.Partial);
        Assert.True(cleared.IsCurrent(clock.Now));
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
        vulnerable = true;
        var reopened = await Refresh(db, clock, store);
        Assert.Equal(reopened.Refresh.SyncedAtUtc, Assert.Single(reopened.Managed()).FoundAt);
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task DeviceDetailRequiresRecentEvidenceAndNeverAddsCisaThroughAnotherList()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, both) = Seed(db);
        var other = new Host("other", "TEST-02", "macOS 15.0");
        var extra = Vulnerability.Create("CVE-2026-12345");
        foreach (var v in new[] { both, extra })
            v.ApplyVulnCheckEntry(DateTimeOffset.UtcNow.AddDays(-10), "vendor", "product", null, null, false);
        var a = Assess(db, "browser", "1");
        db.AddRange(extra, other, Receipt(other), new InstalledApplication(host.Id, "Browser", "1"),
            new InstalledApplication(other.Id, "Browser", "2"), Proven(a, both), Proven(a, extra));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var repository = new VulnerabilityRepository(db);
        var current = Assert.Single(await repository.GetHostVulnCheckSourcesAsync(host.Id, Ct));
        Assert.Equal(extra.CveId, current.CveId);
        Assert.Empty(await repository.GetHostVulnCheckSourcesAsync(other.Id, Ct));

        var receipt = await db.SoftwareInventoryReceipts.SingleAsync(r => r.HostId == host.Id);
        receipt.Record(DateTimeOffset.UtcNow.AddDays(-2), true, PackageScan.Omitted);
        await db.SaveChangesAsync();
        Assert.Empty(await repository.GetHostVulnCheckSourcesAsync(host.Id, Ct));
    }

    [Fact]
    public async Task HiddenCopyIsReportOnlyAndSigningOutCannotClearIt()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        db.Entry(host).Property(h => h.OperatingSystem).CurrentValue = "Windows 11 Pro 24H2 (26100)";
        db.Entry(host).Property(h => h.OperatingSystemId).CurrentValue = null;
        db.Entry(host).Property(h => h.OperatingSystemVersionId).CurrentValue = "26100.1200";
        var clock = new Clock();
        var store = Evidence(clock, v, (p, version) => p.Part == "a" && version == "1");
        const string title = "Browser";
        Assess(db, "browser", "2");
        db.Add(new InstalledApplication(host.Id, title, "2"));
        db.SoftwareInventoryReceipts.Local.Single().Record(clock.Now, true, PackageScan.Omitted, [new(title, "1", true)], true);

        var active = await Refresh(db, clock, store);
        var found = Assert.Single(active.Findings);
        Assert.Equal("1", found.Version);
        var copy = Assert.Single(found.Products!);
        Assert.True(copy.PerUser);
        Assert.Null(copy.MappingId);
        Assert.Equal(2, active.Refresh.Coverage!.AssessedApplications);
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, PackageScan.Omitted, [], false);
        var signedOut = await Refresh(db, clock, store);
        Assert.Empty(signedOut.Findings);
        Assert.Equal(1, signedOut.Refresh.Coverage!.HeldFindings);
        Assert.False(signedOut.IsCurrent(clock.Now));
        Assert.Equal(found.FoundAt, (await db.HostKevExposures.SingleAsync()).FirstSeenUtc);

        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, PackageScan.Omitted, [new(title, "1", true)], true);
        Assert.Equal(found.FoundAt, Assert.Single((await Refresh(db, clock, store)).Findings).FoundAt);
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, PackageScan.Omitted, [], true);
        Assert.Empty((await Refresh(db, clock, store)).Findings);
        Assert.Empty(await db.HostKevExposures.ToListAsync());
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
    }

    [Fact]
    public async Task ASecondProductCannotDiscardAStillUnresolvedInstallationOfTheSameCve()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var store = Evidence(clock, v, (_, version) => version == "1");
        db.AddRange(new InstalledApplication(host.Id, "Google Chrome", "1"),
            new InstalledApplication(host.Id, "Microsoft Edge", "1"));
        var original = Assert.Single((await Refresh(db, clock, store)).Findings);
        Assert.Equal(2, original.Products!.Count);

        var edge = await db.InstalledApplications.SingleAsync(a => a.Name == "Microsoft Edge");
        db.Entry(edge).Property(a => a.Version).CurrentValue = "unknown";
        var reduced = Assert.Single((await Refresh(db, clock, store)).Findings);
        Assert.Equal("Google Chrome", Assert.Single(reduced.Products!).Product);
        var chrome = await db.InstalledApplications.SingleAsync(a => a.Name == "Google Chrome");
        db.Entry(chrome).Property(a => a.Version).CurrentValue = "2";
        var unresolved = await Refresh(db, clock, store);
        Assert.Empty(unresolved.Findings);
        Assert.Equal(1, unresolved.Refresh.Coverage!.HeldFindings);
        Assert.Equal(original.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);

        edge = await db.InstalledApplications.SingleAsync(a => a.Name == "Microsoft Edge");
        db.Entry(edge).Property(a => a.Version).CurrentValue = "2";
        await Refresh(db, clock, store);
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("legacy")]
    [InlineData("changed-os")]
    [InlineData("expired")]
    [InlineData("expiring")]
    [InlineData("omitted")]
    public async Task OnlyASuccessfulFreshInventoryResolvesAPackageClock(string condition)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var first = clock.Now.AddDays(-4);
        var store = Evidence(clock, v, (_, _) => false);
        var pkg = PackageAssessment.Queue("Debian:12", "openssl", "1");
        pkg.RecordAssessment(1, 1);
        db.AddRange(pkg, PackageVulnerabilityMatch.Create(pkg.Id, v.Id),
            new InstalledPackage(host.Id, "openssl", "1", "dpkg"), Earlier(host, v, first, "openssl", "osv"));
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        if (condition == "failed") receipt.Record(clock.Now, true, PackageScan.Incomplete);
        if (condition == "omitted") db.Remove(receipt);
        if (condition == "legacy")
        {
            receipt.Record(clock.Now, true, PackageScan.Legacy);
            Assert.Null(receipt.PackagesComplete);
        }
        if (condition == "changed-os")
        {
            receipt.Record(clock.Now, true, PackageScan.Complete, [new("Browser", "1", true)], true);
            receipt.RecordOperatingSystem(clock.Now, systemChanged: true);
            Assert.Null(receipt.ApplicationsUtc);
            Assert.Null(receipt.PackagesUtc);
            Assert.Null(receipt.AllUserProfilesScanned);
            Assert.Empty(receipt.AdditionalVersions());
        }
        if (condition is "expired" or "expiring")
        {
            receipt.Record(clock.Now.AddHours(-24).AddMinutes(condition == "expired" ? -1 : 1), true, PackageScan.Complete);
            receipt.Record(clock.Now, true, PackageScan.Omitted);
        }
        var unverified = await Refresh(db, clock, store);
        Assert.Empty(unverified.Findings);
        Assert.False(unverified.IsCurrent(clock.Now));
        var coverage = unverified.Refresh.Coverage!;
        Assert.Equal(1, coverage.HeldFindings);
        Assert.Equal(0, coverage.AssessedPackages);
        Assert.Equal(condition == "failed" ? 1 : 0, coverage.FailedDevices);
        Assert.Equal(condition is "expired" or "expiring" ? 1 : 0, coverage.StaleDevices);
        Assert.Equal(first, (await db.HostKevExposures.SingleAsync()).LastSeenUtc);

        if (condition == "omitted") db.Add(Receipt(host));
        else (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, PackageScan.Complete);
        var resumed = await Refresh(db, clock, store);
        Assert.Equal(first, Assert.Single(resumed.Managed()).FoundAt);
        Assert.Equal(0, resumed.Refresh.Coverage!.HeldFindings);
        db.Remove(await db.InstalledPackages.SingleAsync());
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, PackageScan.Complete);
        await Refresh(db, clock, store);
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
        Assert.Empty(await db.HostKevExposures.ToListAsync());
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task IndependentPackageEvidenceIsPositiveOnlyAndCannotBeRenewedByAnOlderWriter()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var store = Evidence(clock, v, (_, _) => false);
        var pkg = PackageAssessment.Queue("Debian:12", "openssl", "1");
        pkg.RecordFailure("One notice is unresolved", [v.CveId, "CVE-2025-1111"]);
        var other = PackageAssessment.Queue("Debian:12", "zlib", "2");
        other.RecordFailure("One notice is unresolved", [v.CveId]);
        var first = DateTimeOffset.FromUnixTimeSeconds(clock.Now.AddHours(-72).ToUnixTimeSeconds());
        db.AddRange(pkg, other, new InstalledPackage(host.Id, "openssl", "1", "dpkg"),
            new InstalledPackage(host.Id, "zlib", "3", "dpkg"), Earlier(host, v, first, "openssl", "osv"));

        var partial = await Refresh(db, clock, store);
        Assert.True(partial.IsCurrent(clock.Now));
        var finding = Assert.Single(partial.Managed());
        Assert.Equal("openssl", Assert.Single(finding.Products!).Product);
        Assert.Equal(v.CveId, finding.Cve);
        Assert.Equal(first, finding.FoundAt);
        Assert.True(partial.Refresh.Coverage!.Partial);
        Assert.Equal(1, partial.Refresh.Coverage.FailedDevices);
        Assert.Equal(0, partial.Refresh.Coverage.AssessedPackages);

        var oldWriter = await db.PackageAssessments.SingleAsync(a => a.Id == pkg.Id);
        db.Entry(oldWriter).Property(a => a.LastAssessedUtc).CurrentValue = clock.Now;
        var unknown = await Refresh(db, clock, store);
        Assert.Empty(unknown.Findings);
        Assert.False(unknown.IsCurrent(clock.Now));
        Assert.Equal(1, unknown.Refresh.Coverage!.HeldFindings);

        var failed = await db.PackageAssessments.SingleAsync(a => a.Id == pkg.Id);
        failed.RecordFailure("Enumeration failed");
        Assert.Null(failed.PartialCveIds);
        Assert.Empty((await Refresh(db, clock, store)).Findings);
        var recovered = await db.PackageAssessments.SingleAsync(a => a.Id == pkg.Id);
        recovered.RecordAssessment(1, 1);
        db.Add(PackageVulnerabilityMatch.Create(pkg.Id, v.Id));
        Assert.Equal(first, Assert.Single((await Refresh(db, clock, store)).Managed()).FoundAt);
    }

    [Fact]
    public async Task APartialPositiveIsLabelledAndAnIncompleteZeroIsUnavailable()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var store = Evidence(clock, v, (_, version) => version == "1");
        var unknown = new Host("other", "S-2", "Unknown Linux", operatingSystemId: "newos", operatingSystemVersionId: "1");
        var suggested = CpeMapping.Discover(CpeSubjectKind.Application, "candidate", "Candidate");
        suggested.Suggest("vendor", "candidate", CpeSuggestionSource.Dictionary, null);
        db.AddRange(unknown, Receipt(unknown), suggested, new InstalledApplication(host.Id, "Candidate", "2"),
            new InstalledApplication(host.Id, "Google Chrome", "1"), new InstalledApplication(host.Id, "Unmapped", "5"));
        var active = await Refresh(db, clock, store);
        var coverage = active.Refresh.Coverage!;
        Assert.True(coverage.Partial);
        Assert.True(coverage.UnmappedTitles >= 1);
        Assert.Equal(1, coverage.SuggestedTitles);
        Assert.Equal(1, coverage.UnsupportedDevices);
        var query = new GetIntegrationKevFindingsQueryHandler(Repo(db, store), clock);
        var feed = await query.Handle(new(), Ct);
        Assert.True(feed.SourceOk);
        Assert.True(feed.Partial);
        Assert.Single(feed.Findings);
        var json = JsonSerializer.SerializeToElement(feed, JsonSerializerOptions.Web);
        Assert.Equal(KevCoverage.Version, json.GetProperty("assessment_version").GetString());
        Assert.Equal(2, json.GetProperty("coverage").GetProperty("managed_devices").GetInt32());
        Assert.True(json.GetProperty("coverage").GetProperty("partial").GetBoolean());
        Assert.Equal("nvd-kev", json.GetProperty("findings")[0].GetProperty("evidence_source").GetString());
        var ui = JsonSerializer.SerializeToElement(coverage, JsonSerializerOptions.Web);
        Assert.Equal(2, ui.GetProperty("managedDevices").GetInt32());

        db.Remove(await db.InstalledApplications.SingleAsync(a => a.Name == "Google Chrome"));
        var zero = await Refresh(db, clock, store);
        Assert.False(zero.IsCurrent(clock.Now));
        var unavailable = await query.Handle(new(), Ct);
        Assert.False(unavailable.SourceOk);
        Assert.True(unavailable.Partial);
        Assert.Equal(1, unavailable.Coverage!.HeldFindings);
        Assert.Empty(unavailable.Findings);
    }
}
