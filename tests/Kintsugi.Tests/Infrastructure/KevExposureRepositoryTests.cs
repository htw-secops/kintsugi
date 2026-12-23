using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;
using Kintsugi.Application.Autonomy.Commands.RecordKevExposures;
using Kintsugi.Application.Vulnerabilities.Commands.ResetCpeMapping;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.Tests.Infrastructure;

public partial class KevExposureRepositoryTests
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

    private static bool RunPostgreSql => Environment.GetEnvironmentVariable("KINTSUGI_TEST_KEV_POSTGRES") == "1";

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (!RunPostgreSql) Skip = "Runs in the isolated PostgreSQL CI step.";
        }
    }

    private static DbContextOptionsBuilder<ApplicationDbContext> PostgreSqlOptions()
    {
        // Only the disposable cluster started by pg_virtualenv. Never read the application's connection string.
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = int.Parse(Environment.GetEnvironmentVariable("PGPORT")!),
            Username = Environment.GetEnvironmentVariable("PGUSER"),
            Password = Environment.GetEnvironmentVariable("PGPASSWORD"),
            Database = $"kev_test_{Guid.NewGuid():N}",
            Pooling = false
        };
        return new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(connection.ConnectionString, pg => pg.MigrationsHistoryTable("__ef_migrations_history", "patching"));
    }

    private static KevExposureRepository Repo(ApplicationDbContext db, KevEvidenceStore? store = null) =>
        new(db, store ?? new KevEvidenceStore());

    // Use only columns that existed when the ledger was first written. Saving a
    // current EF Host would reference columns added by the upgrade under test.
    private static Task InsertLegacyHost(ApplicationDbContext db, Host host) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO patching.hosts
                ("Id", "Hostname", "SerialNumber", "CreatedAtUtc", "Role", "PatchMode", "Status", "RemovalRequested")
            VALUES ({host.Id}, {host.Hostname}, {host.SerialNumber}, {host.CreatedAtUtc},
                    {host.Role.ToString()}, {host.PatchMode.ToString()}, {host.Status.ToString()}, false)
            """);

    private sealed class AdvisoryIndex(string cve, Func<KevProduct, string, bool?> applies) : INvdKevIndex
    {
        public IEnumerable<(KevProduct Product, string Cve)> ApplicationRules => [];
        public IReadOnlyDictionary<string, DateTimeOffset?> Published { get; } =
            new Dictionary<string, DateTimeOffset?> { [cve] = DateTimeOffset.UtcNow.AddYears(-2) };
        public IReadOnlySet<string> Unresolved { get; } = new HashSet<string>();
        public IReadOnlyDictionary<string, bool?> Evaluate(KevProduct product, string version, string? platform) =>
            new Dictionary<string, bool?> { [cve] = applies(product, version) };
    }

    private static SoftwareInventoryReceipt Receipt(Host host)
    {
        var r = new SoftwareInventoryReceipt(host.Id);
        r.RecordOperatingSystem(DateTimeOffset.UtcNow);
        r.Record(DateTimeOffset.UtcNow, true, PackageScan.Complete);
        return r;
    }

    private static VulnerabilityMatch Proven(CpeAssessment a, Vulnerability v)
    {
        var match = VulnerabilityMatch.Create(a.Id, v.Id);
        match.RecordEvidence(a.LastAssessedUtc);
        return match;
    }

    private static HostKevExposure Earlier(Host host, Vulnerability v, DateTimeOffset first, string name,
        string source = "nvd-kev")
    {
        var row = HostKevExposure.Create(host.Id, v.CveId, first);
        row.Seen(first, name, "1", evidenceSource: source);
        return row;
    }

    private static (Host, Vulnerability) Seed(ApplicationDbContext db)
    {
        var settings = VulnerabilitySettings.Create(true, null, null, null, null);
        settings.RecordKevRefresh("sample");
        var host = new Host("workstation", " serial-1 ", "Debian 12", operatingSystemId: "debian", operatingSystemVersionId: "12");
        var v = Vulnerability.Create("CVE-2011-0609");
        v.ApplyKevEntry(DateTimeOffset.UtcNow.AddYears(-4), null, false, null, null);
        db.AddRange(settings, host, v, Receipt(host));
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
    public async Task ALegacyWriterCannotReuseAnEarlierApplicabilityCheck()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var a = Assess(db, "acrobat", "26.003.22210");
        db.AddRange(new InstalledApplication(host.Id, "Acrobat", a.Version),
            CpeAssessment.Queue(a.CpeMappingId, "26.004"));
        await db.SaveChangesAsync();
        Assert.True(a.ApplicabilityChecked);

        // The old server replaces matches and advances only its own work cursor.
        db.Entry(a).Property(x => x.LastAssessedUtc).CurrentValue = clock.Now.AddSeconds(-1);
        db.Add(VulnerabilityMatch.Create(a.Id, v.Id));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var vr = new VulnerabilityRepository(db);
        var next = Assert.Single(await vr.GetAssessmentsDueAsync(1, Ct));
        Assert.Equal(a.Id, next.Id);
        Assert.False(next.ApplicabilityChecked);
        Assert.Equal(2, await vr.CountAssessmentsDueAsync(clock.Now.AddDays(-1), Ct));
        var record = new RecordKevExposuresCommandHandler(Repo(db), db, clock);
        var feed = new GetIntegrationKevFindingsQueryHandler(Repo(db), clock);
        Assert.NotNull(await record.Handle(new(), Ct));
        Assert.False((await feed.Handle(new(), Ct)).SourceOk);
        Assert.Equal(1, (await feed.Handle(new(), Ct)).Coverage!.StaleDevices);

        clock.Now = clock.Now.AddMinutes(5);
        await vr.ReplaceMatchesAsync(next.Id, [], Ct);
        next.RecordAssessment(0, 0);
        await db.SaveChangesAsync();
        Assert.NotNull(await record.Handle(new(), Ct));
        var result = await feed.Handle(new(), Ct);
        Assert.False(result.SourceOk); // a single assessed title with no catalogue index cannot certify a clean fleet
        Assert.True(result.Partial);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public async Task AZeroMarkerNeedsAnEmptyExposureTable()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var stamp = new KevExposureRefresh();
        stamp.Record(clock.Now, clock.Now, 0);
        db.AddRange(stamp, HostKevExposure.Create(host.Id, v.CveId, clock.Now.AddSeconds(1)));
        await db.SaveChangesAsync();
        Assert.False((await new GetIntegrationKevFindingsQueryHandler(Repo(db), clock).Handle(new(), Ct)).SourceOk);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AResetPreservesDetectionTimeUntilReconfirmedOrExplicitlyExcluded(bool os, bool exclude)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var first = clock.Now.AddDays(-4);
        var a = Assess(db, os ? "debian" : "app", os ? "12" : "1",
            os ? CpeSubjectKind.OperatingSystem : CpeSubjectKind.Application);
        if (!os) db.Add(new InstalledApplication(host.Id, "App", "1"));
        var other = new Host("other", "serial-2");
        var fresh = Assess(db, "fresh", "2");
        db.AddRange(other, Receipt(other), new InstalledApplication(other.Id, "Fresh", "2"),
            Earlier(host, v, first, os ? "Debian 12" : "App"),
            CpeMapping.Discover(CpeSubjectKind.Application, "unmapped", "Unmapped"),
            new InstalledApplication(host.Id, "Unmapped", "3"));
        await db.SaveChangesAsync();
        var mapping = await db.CpeMappings.SingleAsync(m => m.Id == a.CpeMappingId);
        mapping.Reset();
        db.Remove(a);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var record = new RecordKevExposuresCommandHandler(Repo(db), db, clock);
        Assert.NotNull(await record.Handle(new(), Ct));
        var reset = (await Repo(db).ReadAsync(Ct))!;
        Assert.False(reset.IsCurrent(clock.Now));
        Assert.Equal(1, reset.Refresh.Coverage!.HeldFindings);
        clock.Now = clock.Now.AddMinutes(5);
        mapping = await db.CpeMappings.SingleAsync(m => m.Id == a.CpeMappingId);
        mapping.Suggest("vendor", "new", CpeSuggestionSource.Dictionary, null);
        db.Add(Proven(fresh, v));
        await db.SaveChangesAsync();
        Assert.NotNull(await record.Handle(new(), Ct));
        Assert.Equal(first, (await db.HostKevExposures.SingleAsync(e => e.HostId == host.Id)).LastSeenUtc);
        Assert.Equal(other.Id, Assert.Single((await Repo(db).ReadAsync(Ct))!.Findings).HostId);
        clock.Now = clock.Now.AddMinutes(5);

        if (exclude) mapping.MarkNotApplicable("Reviewed");
        else
        {
            mapping.Confirm("vendor", "new", CpeSuggestionSource.Manual);
            var replacement = CpeAssessment.Queue(mapping.Id, a.Version);
            replacement.RecordAssessment(1, 1);
            db.AddRange(replacement, Proven(replacement, v));
        }
        await db.SaveChangesAsync();
        Assert.NotNull(await record.Handle(new(), Ct));
        var findings = (await Repo(db).ReadAsync(Ct))!.Findings;
        Assert.Contains(findings, f => f.HostId == other.Id);
        if (exclude) Assert.False(await db.HostKevExposures.AnyAsync(e => e.HostId == host.Id));
        else Assert.Equal(first, Assert.Single(findings, f => f.HostId == host.Id).FoundAt);
    }

    [Fact]
    public async Task ASubsequentCommitCannotCertifyTheFailedVersionOrDeleteItsMatches()
    {
        await using var db = Context();
        var (_, v) = Seed(db);
        var a = Assess(db, "example", "1");
        db.Entry(a).Property(x => x.ApplicabilityCheckedUtc).CurrentValue = null;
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
        {
            var assessed = DateTimeOffset.UtcNow.AddDays(reason == "stale" ? -5 : 1);
            db.Entry(a).Property(x => x.LastAssessedUtc).CurrentValue = assessed;
            db.Entry(a).Property(x => x.ApplicabilityCheckedUtc).CurrentValue = assessed;
        }
        if (reason != "uninstalled")
            db.InstalledApplications.Add(new InstalledApplication(reason == "orphan" ? Guid.NewGuid() : host.Id,
                "Acrobat", reason == "different version" ? "9.0" : a.Version));
        await db.SaveChangesAsync();
        var at = new Clock().Now;
        var inventory = await Repo(db).LoadInventoryAsync(at, Ct);
        Assert.NotNull(inventory);
        Assert.True(inventory.Coverage!.Partial);
        Assert.Empty(inventory.Matches);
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
        db.AddRange(other, Receipt(other), new InstalledApplication(other.Id, "Fresh", "2"),
            Earlier(host, v, first, subject == "os" ? "Debian 12" : subject == "package" ? "openssl" : "Other",
                subject == "package" ? "osv" : "nvd-kev"));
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
            if (status == "unchecked") db.Entry(a).Property(x => x.ApplicabilityCheckedUtc).CurrentValue = null;
            if (status is "stale" or "future")
            {
                var assessed = clock.Now.AddDays(status == "stale" ? -4 : 1);
                db.Entry(a).Property(x => x.LastAssessedUtc).CurrentValue = assessed;
                db.Entry(a).Property(x => x.ApplicabilityCheckedUtc).CurrentValue = assessed;
            }
        }
        await db.SaveChangesAsync();
        var store = new KevEvidenceStore();
        var record = new RecordKevExposuresCommandHandler(Repo(db, store), db, clock);
        Assert.NotNull(await record.Handle(new(), Ct));
        var pending = (await Repo(db).ReadAsync(Ct))!;
        Assert.False(pending.IsCurrent(clock.Now));
        Assert.Equal(1, pending.Refresh.Coverage!.HeldFindings);
        Assert.Equal(first, (await db.HostKevExposures.SingleAsync()).FirstSeenUtc);

        // A verified positive elsewhere remains visible while the pending pair retains its clock.
        clock.Now = clock.Now.AddMinutes(5);
        db.Add(Proven(fresh, v));
        await db.SaveChangesAsync();
        Assert.NotNull(await record.Handle(new(), Ct));
        var partial = (await Repo(db).ReadAsync(Ct))!;
        Assert.True(partial.IsCurrent(clock.Now));
        Assert.Equal(other.Id, Assert.Single(partial.Findings).HostId);
        Assert.Equal(first, (await db.HostKevExposures.SingleAsync(e => e.HostId == host.Id)).LastSeenUtc);
        if (status == "unqueued") return;
        if (subject == "package") (await db.PackageAssessments.SingleAsync()).RecordAssessment(0, 0);
        else
        {
            (await db.CpeAssessments.SingleAsync(a => a.Id != fresh.Id)).RecordAssessment(0, 0);
            store.Publish(new(new AdvisoryIndex(v.CveId, (_, version) => version == "2"), clock.Now, null, null));
        }
        clock.Now = clock.Now.AddMinutes(5);
        await db.SaveChangesAsync();
        Assert.NotNull(await record.Handle(new(), Ct));
        Assert.Equal(other.Id, (await db.HostKevExposures.SingleAsync()).HostId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(9)]
    public async Task VendorAlertsDoNotStartOrExtendACisaDetection(int subMicrosecondTicks)
    {
        await using var db = Context();
        var (host, cisa) = Seed(db);
        var clock = new Clock();
        // Force the sub-microsecond case even on machines with a coarser system clock.
        // Both the notification and the feed must use the exact instant PostgreSQL can store.
        var detected = DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds()).AddMicroseconds(727_412);
        clock.Now = detected.AddTicks(subMicrosecondTicks);
        var assessment = Assess(db, "example", "2");
        var vendorOnly = Vulnerability.Create("CVE-2099-1234");
        vendorOnly.ApplyVulnCheckEntry(clock.Now.AddDays(-30), "Vendor", "Example", null, null, false);
        db.AddRange(vendorOnly, new InstalledApplication(host.Id, "Example", "2"),
            Proven(assessment, vendorOnly),
            Proven(assessment, cisa));
        await db.SaveChangesAsync();
        var record = new RecordKevExposuresCommandHandler(Repo(db), db, clock);
        var feed = new GetIntegrationKevFindingsQueryHandler(Repo(db), clock);
        Assert.Equal(detected, await record.Handle(new(), Ct));
        var first = Assert.Single((await feed.Handle(new(), Ct)).Findings);
        Assert.Equal(cisa.CveId, first.Cve);
        Assert.Equal(detected, first.FoundAt);

        vendorOnly.ApplyKevEntry(clock.Now.AddYears(-1), null, false, null, null);
        await db.SaveChangesAsync();
        clock.Now = clock.Now.AddMinutes(5);
        var second = detected.AddMinutes(5);
        Assert.Equal(second, await record.Handle(new(), Ct));
        var updated = await feed.Handle(new(), Ct);
        Assert.Equal(second, updated.SyncedAt);
        Assert.Equal(2, updated.Findings.Count);
        Assert.Equal(second, updated.Findings.Single(x => x.Cve == vendorOnly.CveId).FoundAt);
        Assert.Equal(first.FoundAt, updated.Findings.Single(x => x.Cve == cisa.CveId).FoundAt);

        vendorOnly.ClearKevEntry();
        await db.SaveChangesAsync();
        clock.Now = clock.Now.AddMinutes(5);
        Assert.NotNull(await record.Handle(new(), Ct));
        Assert.Equal(cisa.CveId, Assert.Single((await feed.Handle(new(), Ct)).Findings).Cve);
        Assert.NotNull(vendorOnly.VulnCheckAddedUtc);
    }

    // Run the real reset handler on a second connection after coverage has been read,
    // immediately before PostgreSQL reads application matches. No timing or sleeps involved.
    private sealed class ResetBeforeMatches(Func<CancellationToken, Task> reset) : DbCommandInterceptor
    {
        private bool _coverageRead;
        public bool Committed { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Committed) return result;
            if (command.CommandText.Contains("cpe_assessments") && !command.CommandText.Contains("vulnerability_matches"))
                _coverageRead = true;
            if (!command.CommandText.Contains("vulnerability_matches")) return result;
            Assert.True(_coverageRead);
            await reset(cancellationToken);
            Committed = true;
            return result;
        }
    }

    [PostgreSqlFact]
    [Trait("Category", "KevPostgreSql")]
    public async Task PendingPackagesComeFirstAndLongAdvisoriesSurviveTheUpgrade()
    {
        await using var db = new ApplicationDbContext(PostgreSqlOptions().Options);
        await db.Database.MigrateAsync("20261218003309_NativeKevDetectionClock");
        var previous = OsvAdvisory.Create("fixture-small", ["CVE-2024-1234"]);
        var dated = PackageAssessment.Queue("Debian:12", "existing", "1");
        dated.RecordAssessment(0, 0);
        var pending = PackageAssessment.Queue("Debian:12", "new", "2");
        db.Add(previous);
        await db.SaveChangesAsync();
        // The older schema has no ResolutionCheckedUtc. A previous success remains pending
        // until complete OSV evidence has actually been collected under the new policy.
        foreach (var p in new[] { dated, pending })
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO patching.package_assessments
                    ("Id", "Ecosystem", "Name", "Version", "LastAssessedUtc", "MatchCount", "KnownExploitedCount", "CreatedAtUtc")
                VALUES ({p.Id}, {p.Ecosystem}, {p.Name}, {p.Version}, {p.LastAssessedUtc}, 0, 0, {p.CreatedAtUtc})
                """);
        db.ChangeTracker.Clear();
        await db.Database.MigrateAsync();

        var repository = new VulnerabilityRepository(db);
        var next = Assert.Single(await repository.GetPackageAssessmentsDueAsync(1, Ct));
        Assert.Equal(pending.Id, next.Id);
        var ids = Enumerable.Range(1000, 160).Select(i => $"CVE-2025-{i}").ToArray();
        var advisory = OsvAdvisory.Create("fixture-large", ids);
        Assert.True(advisory.CveIds.Length > 1024);
        await repository.AddOsvAdvisoryAsync(advisory, Ct);
        next.RecordAssessment(ids.Length, 1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var saved = await repository.GetOsvAdvisoriesAsync([previous.OsvId, advisory.OsvId], Ct);
        Assert.Equal(previous.CveIds, saved[previous.OsvId].CveIds);
        Assert.Equal(ids, saved[advisory.OsvId].Cves.ToArray());
        Assert.Equal(ids.Length, (await db.PackageAssessments.SingleAsync(a => a.Id == pending.Id)).MatchCount);
        Assert.Equal(1, await repository.CountPackageAssessmentsDueAsync(DateTimeOffset.UtcNow.AddHours(-1), Ct));
        Assert.Equal(1, await repository.CountAssessedPackagesAsync(Ct));
        (await db.PackageAssessments.SingleAsync(a => a.Id == dated.Id)).RecordAssessment(0, 0);
        await db.SaveChangesAsync();
        Assert.Equal(0, await repository.CountPackageAssessmentsDueAsync(DateTimeOffset.UtcNow.AddHours(-1), Ct));

        // A rejected batch must not take the only slot indefinitely. A successful
        // result committed after the batch began must survive a late error marker.
        var retry = PackageAssessment.Queue("Debian:12", "retry", "3");
        db.Add(retry);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(retry.Id, Assert.Single(await repository.GetPackageAssessmentsDueAsync(1, Ct)).Id);
        db.ChangeTracker.Clear();
        await repository.MarkPackageSaveFailedAsync([retry.Id, pending.Id], next.LastAssessedUtc!.Value.AddMinutes(-1), Ct);
        Assert.NotNull((await db.PackageAssessments.SingleAsync(a => a.Id == retry.Id)).LastError);
        Assert.Null((await db.PackageAssessments.SingleAsync(a => a.Id == pending.Id)).LastError);
        Assert.NotEqual(retry.Id, Assert.Single(await repository.GetPackageAssessmentsDueAsync(1, Ct)).Id);
        Assert.Equal(2, await repository.CountAssessedPackagesAsync(Ct));
        Assert.Equal(1, await repository.CountPackageAssessmentsDueAsync(DateTimeOffset.UtcNow.AddHours(-1), Ct));
    }

    [PostgreSqlFact]
    [Trait("Category", "KevPostgreSql")]
    public async Task AConcurrentMappingResetDoesNotClearTheFleetOrRestartTheClock()
    {
        var options = PostgreSqlOptions();
        await using var admin = new ApplicationDbContext(options.Options);
        await admin.Database.MigrateAsync();
        var (host, cve) = Seed(admin);
        var affected = Assess(admin, "app", "1");
        Assess(admin, "other", "2");
        var first = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(-4).ToUnixTimeSeconds());
        admin.AddRange(new InstalledApplication(host.Id, "App", "1"), new InstalledApplication(host.Id, "Other", "2"),
            Proven(affected, cve), Earlier(host, cve, first, "App"));
        await admin.SaveChangesAsync();
        admin.ChangeTracker.Clear();

        var reset = new ResetCpeMappingCommandHandler(new VulnerabilityRepository(admin), admin);
        var between = new ResetBeforeMatches(ct => reset.Handle(new(affected.CpeMappingId), ct));
        await using var db = new ApplicationDbContext(options.AddInterceptors(between).Options);
        var clock = new Clock();
        var record = new RecordKevExposuresCommandHandler(Repo(db), db, clock);
        var feed = new GetIntegrationKevFindingsQueryHandler(Repo(db), clock);
        var committed = await record.Handle(new(), Ct);
        Assert.True(between.Committed);
        Assert.NotNull(committed);
        Assert.False(await admin.VulnerabilityMatches.AnyAsync());
        var concurrent = await feed.Handle(new(), Ct);
        Assert.True(concurrent.SourceOk);
        Assert.Equal(committed, concurrent.SyncedAt);
        Assert.Equal(first, Assert.Single(concurrent.Findings).FoundAt);

        // The next refresh sees the reset. It cannot renew that reading or close the pair.
        db.ChangeTracker.Clear();
        clock.Now = clock.Now.AddMinutes(16);
        var resetAt = await record.Handle(new(), Ct);
        var expired = await feed.Handle(new(), Ct);
        Assert.False(expired.SourceOk);
        Assert.Equal(resetAt, expired.SyncedAt);
        Assert.Equal(1, expired.Coverage!.HeldFindings);
        Assert.Equal(first, (await admin.HostKevExposures.SingleAsync()).FirstSeenUtc);

        var mapping = await admin.CpeMappings.SingleAsync(m => m.Id == affected.CpeMappingId);
        mapping.Confirm("example", "corrected", CpeSuggestionSource.Manual);
        var reassessed = CpeAssessment.Queue(mapping.Id, "1");
        reassessed.RecordAssessment(1, 1);
        admin.AddRange(reassessed, Proven(reassessed, cve));
        clock.Now = clock.Now.AddMinutes(5);
        await admin.SaveChangesAsync();
        Assert.NotNull(await record.Handle(new(), Ct));
        var restored = await feed.Handle(new(), Ct);
        Assert.True(restored.SourceOk);
        Assert.Equal(first, Assert.Single(restored.Findings).FoundAt);
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task RecheckClosesOnlyTheWrongVersionAndPreservesEarlierDetections()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        var first = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(-4).ToUnixTimeSeconds());
        var legacy = new Host("old", "serial-2");
        if (db.Database.IsNpgsql())
        {
            // Start before the separate retirement of scanner rows. The native table has
            // no product or installed version yet, but its first detection must survive.
            await db.Database.MigrateAsync("20261215191625_AddDeviceLocation");
            await InsertLegacyHost(db, legacy);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO patching.host_kev_exposures
                    ("Id", "HostId", "Cve", "FirstSeenUtc", "LastSeenUtc", "CreatedAtUtc")
                VALUES (gen_random_uuid(), {legacy.Id}, 'CVE-2011-0609', {first}, {first}, {first})
                """);
            var day = new DateTimeOffset(first.UtcDateTime.Date, TimeSpan.Zero);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO patching.kev_backlog_snapshots
                    ("Id", "SnapshotDateUtc", "DevicesOpen", "DevicesWithinTarget", "DevicesOverdue",
                     "DevicesDueWithin7Days", "OverdueNotSeen7Days", "TopCveDevices", "CreatedAtUtc")
                VALUES (gen_random_uuid(), {day}, 11, 8, 3, 2, 0, 0, {first})
                """);
            await db.Database.MigrateAsync();
            Assert.Equal(first, (await db.HostKevExposures.SingleAsync()).FirstSeenUtc);
            Assert.Null(await Repo(db).ReadAsync(Ct));

            // A deployment-day legacy point must neither block the new policy nor be
            // overwritten. A rolled-back API still reads only its own count.
            var history = new KevBacklogSnapshotRepository(db);
            Assert.False(await history.ExistsForDateAsync(first, Ct));
            await history.AddAsync(KevBacklogSnapshot.Record(first, 2, 1, 1, 0, 0, null, 0), Ct);
            await db.SaveChangesAsync();
            Assert.True(await history.ExistsForDateAsync(first, Ct));
            Assert.Equal(2, Assert.Single(await history.GetSinceAsync(day, Ct)).DevicesOpen);
            Assert.Equal(11, await db.Database.SqlQueryRaw<int>(
                """SELECT "DevicesOpen" AS "Value" FROM patching.kev_backlog_snapshots""").SingleAsync());
        }
        else db.AddRange(legacy, HostKevExposure.Create(legacy.Id, "CVE-2011-0609", first));

        var (modern, v) = Seed(db);
        var a = Assess(db, "acrobat", "26.003.22210");
        var old = CpeAssessment.Queue(a.CpeMappingId, "9.4.2");
        old.RecordAssessment(1, 1);
        var queued = CpeAssessment.Queue(a.CpeMappingId, "26.004");
        db.AddRange(old, queued, Receipt(legacy),
            new InstalledApplication(modern.Id, "Acrobat", a.Version),
            new InstalledApplication(legacy.Id, "Acrobat", old.Version),
            VulnerabilityMatch.Create(a.Id, v.Id), Proven(old, v),
            Earlier(modern, v, first, "Acrobat"));
        // Simulate a pre-migration match. The cached count may also lag a new listing.
        db.Entry(a).Property(x => x.ApplicabilityCheckedUtc).CurrentValue = null;
        await db.SaveChangesAsync();

        // Only start evaluating freshness once migrations and fixture writes have finished.
        var clock = new Clock();
        var vr = new VulnerabilityRepository(db);
        Assert.Equal(a.Id, Assert.Single(await vr.GetAssessmentsDueAsync(1, Ct)).Id);
        Assert.Equal(2, await vr.CountAssessmentsDueAsync(clock.Now.AddDays(-1), Ct));
        var store = new KevEvidenceStore();
        var record = new RecordKevExposuresCommandHandler(Repo(db, store), db, clock);
        Assert.NotNull(await record.Handle(new(), Ct));
        Assert.Equal(1, (await Repo(db).ReadAsync(Ct))!.Refresh.Coverage!.HeldFindings);
        Assert.Equal(2, await db.HostKevExposures.CountAsync());
        store.Publish(new(new AdvisoryIndex(v.CveId, (_, version) => version == "9.4.2"), clock.Now, null, null));
        clock.Now = clock.Now.AddMinutes(5);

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
        store.Publish(new(new AdvisoryIndex(v.CveId, (_, _) => false), clock.Now, null, null));
        await db.SaveChangesAsync();
        clock.Now = clock.Now.AddMinutes(5);
        Assert.NotNull(await record.Handle(new(), Ct));
        var cleared = await Repo(db).ReadAsync(Ct);
        Assert.False(cleared!.IsCurrent(clock.Now)); // OS coverage is still missing
        Assert.Empty(cleared.Findings);
        Assert.Empty(await db.HostKevExposures.ToListAsync());
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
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
        db.VulnerabilityMatches.Add(Proven(a, v));
        await db.SaveChangesAsync();
        var inventory = await Repo(db).LoadInventoryAsync(new Clock().Now, Ct);
        Assert.NotNull(inventory);
        Assert.Equal(expected, inventory.Matches.Count > 0);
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
        Assert.NotNull(inventory);
        Assert.Equal(expected, inventory.Matches.Count > 0);
        if (expected) Assert.Equal(v.CveId, Assert.Single(inventory!.Matches).Cve);
    }

    // IP-1340: a kernel package of another ABI than the running kernel is installed, not running, and is not an open KEV.
    [Theory]
    [InlineData("linux", "6.8.0-138.150", "6.8.0-138-generic", true)]
    [InlineData("linux", "6.8.0-100.100", "6.8.0-138-generic", false)]
    [InlineData("linux-hwe-6.8", "6.8.0-100.100~22.04.1", "6.8.0-138-generic", false)]
    [InlineData("linux-image-6.8.0-100-generic", "6.8.0-100.100", "6.8.0-138-generic", false)]
    [InlineData("linux", "6.8.0-100.100", null, true)]
    [InlineData("linux", "6.8.0-100.100", "not-a-kernel", true)]
    [InlineData("openssl", "6.8.0-100.100", "6.8.0-138-generic", true)]
    public async Task AKernelPackageThatIsNotTheRunningKernelIsNotCounted(string name, string version, string? running, bool expected)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        host.RecordRunningKernel(running);
        var a = PackageAssessment.Queue("Debian:12", name, version);
        a.RecordAssessment(1, 1);
        // The kernel that is running is installed too (a package whose version carries its ABI): without one, nothing is hidden.
        db.AddRange(a, new InstalledPackage(host.Id, name, version, "dpkg"), new InstalledPackage(host.Id, "linux-signed-hwe-6.8", "6.8.0-138.150", "dpkg"),
            PackageVulnerabilityMatch.Create(a.Id, v.Id));
        await db.SaveChangesAsync();
        var inventory = await Repo(db).LoadInventoryAsync(new Clock().Now, Ct);
        Assert.NotNull(inventory);
        Assert.Equal(expected, inventory.Matches.Count > 0);
    }

    // Review finding 1: Debian reports the source package, whose version never carries the kernel ABI. Nothing then shows the
    // running kernel, so every kernel package is counted, the running kernel's included.
    [Fact]
    public async Task OnDebianTheSourcePackageIsCountedBecauseNoPackageCarriesTheRunningAbi()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        host.RecordRunningKernel("6.1.0-28-amd64");
        var a = PackageAssessment.Queue("Debian:12", "linux", "6.1.119-1");
        a.RecordAssessment(1, 1);
        db.AddRange(a, new InstalledPackage(host.Id, "linux", "6.1.119-1", "dpkg"), PackageVulnerabilityMatch.Create(a.Id, v.Id));
        await db.SaveChangesAsync();
        var inventory = await Repo(db).LoadInventoryAsync(new Clock().Now, Ct);
        Assert.NotNull(inventory);
        Assert.Equal(v.CveId, Assert.Single(inventory!.Matches).Cve);
    }

    [Fact]
    public async Task AnOldKernelIsHiddenOnceAnotherPackageCarriesTheRunningAbi()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        host.RecordRunningKernel("6.8.0-138-generic");
        var old = PackageAssessment.Queue("Debian:12", "linux-hwe-6.8", "6.8.0-100.100~22.04.1");
        old.RecordAssessment(1, 1);
        db.AddRange(old, new InstalledPackage(host.Id, "linux-hwe-6.8", "6.8.0-100.100~22.04.1", "dpkg"),
            new InstalledPackage(host.Id, "linux-signed-hwe-6.8", "6.8.0-138.150~22.04.1", "dpkg"),
            PackageVulnerabilityMatch.Create(old.Id, v.Id));
        await db.SaveChangesAsync();
        var inventory = await Repo(db).LoadInventoryAsync(new Clock().Now, Ct);
        Assert.NotNull(inventory);
        Assert.Empty(inventory!.Matches);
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
        db.AddRange(new InstalledApplication(host.Id, "Acrobat", a.Version), Proven(a, v),
            AssetRecord.Create("SERIAL-1", asset, clock.Now.AddHours(-registerAge)));
        await db.SaveChangesAsync();
        var refreshed = await new RecordKevExposuresCommandHandler(Repo(db), db, clock).Handle(new(), Ct);
        Assert.NotNull(refreshed);
        var detection = Assert.Single((await Repo(db).ReadAsync(Ct))!.Findings);
        Assert.Equal(status, detection.AssetStatus);
        Assert.Equal(refreshed, detection.FoundAt);
    }
}
