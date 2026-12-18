using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;
using Kintsugi.Application.Autonomy.Commands.RecordKevExposures;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Infrastructure;

public class KevExposureRepositoryTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow.AddMinutes(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ApplicationDbContext Context() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static KevExposureRepository Repo(ApplicationDbContext db) =>
        new(db, new VulnerabilityRepository(db), new InstalledPackageRepository(db));

    private static (Host, Vulnerability) Seed(ApplicationDbContext db)
    {
        var settings = VulnerabilitySettings.Create(true, null, null, null, null);
        settings.RecordKevRefresh("sample");
        var host = new Host("workstation", " serial-1 ", "Debian 12", operatingSystemId: "debian", operatingSystemVersionId: "12");
        var v = Vulnerability.Create("CVE-2011-0609");
        v.ApplyKevEntry(DateTimeOffset.UtcNow.AddYears(-4), null, false, null, null);
        db.AddRange(settings, host, v);
        return (host, v);
    }

    private static CpeAssessment Assess(ApplicationDbContext db, string key, string version,
        CpeSubjectKind kind = CpeSubjectKind.Application, bool confirmed = true)
    {
        var mapping = CpeMapping.Discover(kind, key, key);
        if (confirmed) mapping.Confirm("example", "product", CpeSuggestionSource.Manual);
        var a = CpeAssessment.Queue(mapping.Id, version);
        a.RecordAssessment(0, 0);
        db.AddRange(mapping, a);
        return a;
    }

    [Fact]
    public async Task ASubsequentCommitCannotCertifyTheFailedVersionOrDeleteItsMatches()
    {
        await using var db = Context();
        var (_, v) = Seed(db);
        var a = Assess(db, "example", "1");
        db.Entry(a).Property(x => x.ApplicabilityChecked).CurrentValue = false;
        var b = CpeAssessment.Queue(a.CpeMappingId, "2");
        db.AddRange(b, VulnerabilityMatch.Create(a.Id, v.Id));
        await db.SaveChangesAsync();
        var repo = new VulnerabilityRepository(db);
        await repo.ReplaceMatchesAsync(a.Id, [], Ct);
        a.RecordAssessment(0, 0);
        repo.DetachCpeAssessment(a);
        repo.DetachAssessedVulnerabilities();
        b.RecordAssessment(0, 0);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.False((await db.CpeAssessments.SingleAsync(x => x.Id == a.Id)).ApplicabilityChecked);
        Assert.True((await db.CpeAssessments.SingleAsync(x => x.Id == b.Id)).ApplicabilityChecked);
        Assert.Equal(a.Id, (await db.VulnerabilityMatches.SingleAsync()).CpeAssessmentId);
    }

    [Theory]
    [InlineData("uninstalled")]
    [InlineData("different version")]
    [InlineData("orphan")]
    [InlineData("failed")]
    [InlineData("unconfirmed")]
    [InlineData("stale")]
    [InlineData("retired")]
    [InlineData("future")]
    public async Task UnhealthyInputsCannotCertifyAnEmptyFleet(string reason)
    {
        await using var db = Context();
        var (host, _) = Seed(db);
        var a = Assess(db, "acrobat", "26.003.22210", confirmed: reason != "unconfirmed");
        if (reason == "failed") a.RecordFailure("NVD offline");
        if (reason == "retired")
        {
            host.RequestRemoval();
            db.Hosts.Add(new Host("other", "other-serial"));
        }
        if (reason == "stale" || reason == "future")
            db.Entry(a).Property(x => x.LastAssessedUtc).CurrentValue =
                DateTimeOffset.UtcNow.AddDays(reason == "stale" ? -5 : 1);
        if (reason != "uninstalled")
            db.InstalledApplications.Add(new InstalledApplication(reason == "orphan" ? Guid.NewGuid() : host.Id,
                "Acrobat", reason == "different version" ? "9.0" : a.Version));
        await db.SaveChangesAsync();
        Assert.Null(await Repo(db).LoadInventoryAsync(new Clock().Now, Ct));
    }

    public static IEnumerable<object[]> PendingVersions =>
        from subject in new[] { "application", "os", "package" }
        from status in new[] { "unqueued", "queued", "stale", "failed", "future", "unchecked" }
        where subject != "package" || status != "unchecked"
        select new object[] { subject, status };

    [Theory]
    [MemberData(nameof(PendingVersions))]
    public async Task AFreshSubjectCannotClearAnotherSubjectsPendingDetection(string subject, string status)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var first = clock.Now.AddDays(-4);
        var other = new Host("other", "serial-2");
        var fresh = Assess(db, "fresh", "2");
        db.AddRange(other, new InstalledApplication(other.Id, "Fresh", "2"),
            HostKevExposure.Create(host.Id, v.CveId, first));
        if (subject == "package")
        {
            db.Add(new InstalledPackage(host.Id, "openssl", "1", "dpkg"));
            var a = PackageAssessment.Queue("Debian:12", "openssl", "1");
            if (status != "unqueued") db.Add(a);
            if (status == "failed") a.RecordFailure("temporary failure");
            if (status is "stale" or "future")
                db.Entry(a).Property(x => x.LastAssessedUtc).CurrentValue = clock.Now.AddDays(status == "stale" ? -4 : 1);
        }
        else
        {
            var os = subject == "os";
            if (!os) db.Add(new InstalledApplication(host.Id, "Other", "1"));
            var a = Assess(db, os ? "debian" : "other", os ? "12" : "1",
                os ? CpeSubjectKind.OperatingSystem : CpeSubjectKind.Application);
            if (status == "unqueued") db.Remove(a);
            if (status == "queued") a.MarkDue();
            if (status == "failed") a.RecordFailure("temporary failure");
            if (status == "unchecked") db.Entry(a).Property(x => x.ApplicabilityChecked).CurrentValue = false;
            if (status is "stale" or "future")
                db.Entry(a).Property(x => x.LastAssessedUtc).CurrentValue = clock.Now.AddDays(status == "stale" ? -4 : 1);
        }
        await db.SaveChangesAsync();
        var record = new RecordKevExposuresCommandHandler(Repo(db), db, clock);
        Assert.Null(await record.Handle(new(), Ct));
        Assert.Equal(first, (await db.HostKevExposures.SingleAsync()).FirstSeenUtc);

        // Even a valid positive elsewhere cannot close this pair. A real zero on this host can.
        db.Add(VulnerabilityMatch.Create(fresh.Id, v.Id));
        await db.SaveChangesAsync();
        Assert.Null(await record.Handle(new(), Ct));
        Assert.Equal(first, (await db.HostKevExposures.SingleAsync()).LastSeenUtc);
        if (status == "unqueued") return;
        if (subject == "package") (await db.PackageAssessments.SingleAsync()).RecordAssessment(0, 0);
        else (await db.CpeAssessments.SingleAsync(a => a.Id != fresh.Id)).RecordAssessment(0, 0);
        await db.SaveChangesAsync();
        Assert.NotNull(await record.Handle(new(), Ct));
        Assert.Equal(other.Id, (await db.HostKevExposures.SingleAsync()).HostId);
    }

    [Fact]
    public async Task VendorAlertsDoNotStartOrExtendACisaDetection()
    {
        await using var db = Context();
        var (host, cisa) = Seed(db);
        var clock = new Clock();
        var assessment = Assess(db, "example", "2");
        var vendorOnly = Vulnerability.Create("CVE-2099-1234");
        vendorOnly.ApplyVulnCheckEntry(clock.Now.AddDays(-30), "Vendor", "Example", null, null, false);
        db.AddRange(vendorOnly, new InstalledApplication(host.Id, "Example", "2"),
            VulnerabilityMatch.Create(assessment.Id, vendorOnly.Id),
            VulnerabilityMatch.Create(assessment.Id, cisa.Id));
        await db.SaveChangesAsync();
        var record = new RecordKevExposuresCommandHandler(Repo(db), db, clock);
        var feed = new GetIntegrationKevFindingsQueryHandler(Repo(db), clock);
        Assert.NotNull(await record.Handle(new(), Ct));
        var first = Assert.Single((await feed.Handle(new(), Ct)).Findings);
        Assert.Equal(cisa.CveId, first.Cve);

        vendorOnly.ApplyKevEntry(clock.Now.AddYears(-1), null, false, null, null);
        await db.SaveChangesAsync();
        clock.Now = clock.Now.AddMinutes(5);
        Assert.NotNull(await record.Handle(new(), Ct));
        var updated = (await feed.Handle(new(), Ct)).Findings;
        Assert.Equal(2, updated.Count);
        Assert.Equal(clock.Now, updated.Single(x => x.Cve == vendorOnly.CveId).FoundAt);
        Assert.Equal(first.FoundAt, updated.Single(x => x.Cve == cisa.CveId).FoundAt);

        vendorOnly.ClearKevEntry();
        await db.SaveChangesAsync();
        clock.Now = clock.Now.AddMinutes(5);
        Assert.NotNull(await record.Handle(new(), Ct));
        Assert.Equal(cisa.CveId, Assert.Single((await feed.Handle(new(), Ct)).Findings).Cve);
        Assert.NotNull(vendorOnly.VulnCheckAddedUtc);
    }

    [Fact]
    public async Task RecheckClosesOnlyTheWrongVersionAndPreservesEarlierDetections()
    {
        await using var db = Context();
        var (modern, v) = Seed(db);
        var legacy = new Host("old", "serial-2");
        var a = Assess(db, "acrobat", "26.003.22210");
        var old = CpeAssessment.Queue(a.CpeMappingId, "9.4.2");
        old.RecordAssessment(1, 1);
        var queued = CpeAssessment.Queue(a.CpeMappingId, "26.004");
        var clock = new Clock();
        var first = clock.Now.AddDays(-4);
        db.AddRange(legacy, old, queued,
            new InstalledApplication(modern.Id, "Acrobat", a.Version),
            new InstalledApplication(legacy.Id, "Acrobat", old.Version),
            VulnerabilityMatch.Create(a.Id, v.Id), VulnerabilityMatch.Create(old.Id, v.Id),
            HostKevExposure.Create(modern.Id, v.CveId, first), HostKevExposure.Create(legacy.Id, v.CveId, first));
        // Simulate a pre-migration match. The cached count may also lag a new listing.
        db.Entry(a).Property(x => x.ApplicabilityChecked).CurrentValue = false;
        await db.SaveChangesAsync();

        var vr = new VulnerabilityRepository(db);
        Assert.Equal(a.Id, Assert.Single(await vr.GetAssessmentsDueAsync(1, Ct)).Id);
        Assert.Equal(2, await vr.CountAssessmentsDueAsync(clock.Now.AddDays(-1), Ct));
        var record = new RecordKevExposuresCommandHandler(Repo(db), db, clock);
        Assert.Null(await record.Handle(new(), Ct));
        Assert.Equal(2, await db.HostKevExposures.CountAsync());

        await vr.ReplaceMatchesAsync(a.Id, [], Ct);
        a.RecordAssessment(0, 0);
        await db.SaveChangesAsync();
        Assert.NotNull(await record.Handle(new(), Ct));
        var feed = await new GetIntegrationKevFindingsQueryHandler(Repo(db), clock).Handle(new(), Ct);
        Assert.True(feed.SourceOk);
        var kept = Assert.Single(feed.Findings);
        Assert.Equal(("SERIAL-2", "9.4.2", first), (kept.Serial, kept.InstalledVersion, kept.FoundAt));
        Assert.True(v.KnownExploited);

        await vr.ReplaceMatchesAsync(old.Id, [], Ct);
        old.RecordAssessment(0, 0);
        await db.SaveChangesAsync();
        clock.Now = clock.Now.AddMinutes(5);
        Assert.NotNull(await record.Handle(new(), Ct));
        var cleared = await Repo(db).ReadAsync(Ct);
        Assert.True(cleared!.IsCurrent(clock.Now));
        Assert.Empty(cleared.Findings);
        Assert.False(cleared.IsCurrent(clock.Now.AddMinutes(16)));
    }

    [Theory]
    [InlineData("debian", "12", true)]
    [InlineData("debian", "11", false)]
    [InlineData("ubuntu", "12", false)]
    public async Task OperatingSystemMatchesAreVersionSpecific(string subject, string version, bool expected)
    {
        await using var db = Context();
        var (_, v) = Seed(db);
        var a = Assess(db, subject, version, CpeSubjectKind.OperatingSystem);
        db.VulnerabilityMatches.Add(VulnerabilityMatch.Create(a.Id, v.Id));
        await db.SaveChangesAsync();
        var inventory = await Repo(db).LoadInventoryAsync(new Clock().Now, Ct);
        Assert.Equal(expected, inventory != null);
        if (expected) Assert.Equal(v.CveId, Assert.Single(inventory!.Matches).Cve);
    }

    [Theory]
    [InlineData("Debian:12", "1.2.3", true)]
    [InlineData("Debian:11", "1.2.3", false)]
    [InlineData("Debian:12", "1.2.4", false)]
    public async Task PackageMatchesNeedTheInstalledVersionAndDistribution(string ecosystem, string version, bool expected)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var a = PackageAssessment.Queue(ecosystem, "openssl", version);
        a.RecordAssessment(1, 1);
        db.AddRange(a, new InstalledPackage(host.Id, "openssl", "1.2.3", "dpkg"),
            PackageVulnerabilityMatch.Create(a.Id, v.Id));
        await db.SaveChangesAsync();
        var inventory = await Repo(db).LoadInventoryAsync(new Clock().Now, Ct);
        Assert.Equal(expected, inventory != null);
        if (expected) Assert.Equal(v.CveId, Assert.Single(inventory!.Matches).Cve);
    }

    [Theory]
    [InlineData(1, "Deployed")]
    [InlineData(25, null)]
    public async Task RegistrationIsOptionalAndNeverReplacesDetectionTime(int registerAge, string? status)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var a = Assess(db, "acrobat", "9.4.2");
        var clock = new Clock();
        var asset = new AssetFacts(null, "Deployed", null, null, null, null, null, null, null, null, null, null, null);
        db.AddRange(new InstalledApplication(host.Id, "Acrobat", a.Version), VulnerabilityMatch.Create(a.Id, v.Id),
            AssetRecord.Create("SERIAL-1", asset, clock.Now.AddHours(-registerAge)));
        await db.SaveChangesAsync();
        var refreshed = await new RecordKevExposuresCommandHandler(Repo(db), db, clock).Handle(new(), Ct);
        Assert.NotNull(refreshed);
        var detection = Assert.Single((await Repo(db).ReadAsync(Ct))!.Findings);
        Assert.Equal(status, detection.AssetStatus);
        Assert.Equal(refreshed, detection.FoundAt);
    }
}
