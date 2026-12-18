using Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kintsugi.Tests.Infrastructure;

public partial class KevExposureRepositoryTests
{
    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task AnUbuntuDerivativeRequiresArchiveProofOnEveryExactSourceVersion()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        db.Entry(host).Property(h => h.OperatingSystem).CurrentValue = "Pop!_OS 22.04 (Linux)";
        db.Entry(host).Property(h => h.OperatingSystemId).CurrentValue = "pop";
        db.Entry(host).Property(h => h.OperatingSystemVersionId).CurrentValue = "22.04";
        var clock = new Clock();
        var store = Evidence(clock, v, (_, _) => false);
        var repository = new InstalledPackageRepository(db);
        const string ecosystem = "Ubuntu:22.04";
        var verified = new PackageTriple(ecosystem, "example", "1");
        var unverified = new PackageTriple(ecosystem, "other", "2");
        Assert.Null(OsvEcosystem.For("pop", "22.04"));
        Assert.Null(OsvEcosystem.ForPackage("pop", "22.04", "noble"));
        Assert.Null(OsvEcosystem.ForPackage("other", "22.04", "jammy"));
        var matching = PackageAssessment.Queue(ecosystem, verified.Name, verified.Version);
        matching.RecordAssessment(1, 1);
        var wrongRelease = PackageAssessment.Queue(ecosystem, unverified.Name, unverified.Version);
        wrongRelease.RecordAssessment(1, 1);
        var ambiguous = PackageAssessment.Queue(ecosystem, "third", "3");
        ambiguous.RecordFailure("another notice is unresolved", [v.CveId]);
        db.AddRange(matching, wrongRelease, ambiguous,
            PackageVulnerabilityMatch.Create(matching.Id, v.Id), PackageVulnerabilityMatch.Create(wrongRelease.Id, v.Id),
            new InstalledPackage(host.Id, verified.Name, verified.Version, "dpkg", ubuntuArchive: "jammy"),
            new InstalledPackage(host.Id, unverified.Name, unverified.Version, "dpkg", ubuntuArchive: "noble"),
            new InstalledPackage(host.Id, "third", "3", "dpkg"));
        var current = await Refresh(db, clock, store);
        Assert.Equal(verified, Assert.Single(await repository.GetDistinctPackageTriplesAsync(Ct)));
        Assert.Equal(host.Id, Assert.Single(await repository.GetHostIdsForTriplesAsync([verified], Ct)));
        Assert.Empty(await repository.GetHostIdsForTriplesAsync([unverified], Ct));
        Assert.Equal(verified, Assert.Single(await repository.GetHostPackageTriplesAsync(["example", "other"], ["1", "2"], Ct)).Triple);
        Assert.Equal(1, await repository.GetUnsupportedPackageHostCountAsync(Ct));
        Assert.Equal(1, current.Refresh.Coverage!.UnsupportedDevices);
        Assert.Equal(3, current.Refresh.Coverage.Packages);
        Assert.Equal(1, current.Refresh.Coverage.AssessedPackages);
        Assert.Equal(0, current.Refresh.Coverage.FailedDevices);
        Assert.True(current.Refresh.Coverage.Partial);
        var first = Assert.Single(current.Managed());
        Assert.Equal("example", Assert.Single(first.Products!).Product);

        // Metadata disappearing from APT is not an uninstall or evidence of a fix.
        await repository.ReplaceForHostAsync(host.Id, [new InstalledPackage(host.Id, "example", "1", "dpkg")], Ct);
        var unproven = await Refresh(db, clock, store);
        Assert.Empty(await repository.GetDistinctPackageTriplesAsync(Ct));
        Assert.Empty(unproven.Managed());
        Assert.Equal(1, await repository.GetUnsupportedPackageHostCountAsync(Ct));
        Assert.Equal(1, unproven.Refresh.Coverage!.HeldFindings);
        Assert.Equal(first.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        await repository.ReplaceForHostAsync(host.Id, [new InstalledPackage(host.Id, "example", "1", "dpkg", ubuntuArchive: "jammy")], Ct);
        var proven = await Refresh(db, clock, store);
        Assert.Equal(first.FoundAt, Assert.Single(proven.Managed()).FoundAt);
        Assert.Equal(0, await repository.GetUnsupportedPackageHostCountAsync(Ct));
        Assert.Equal(0, proven.Refresh.Coverage!.UnsupportedDevices);
        Assert.DoesNotContain("unsupported", Assert.Single((await Review(db, clock)).Items).Reasons);
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task AnOlderServersDistributionChangeInvalidatesLegacyPackageEvidence()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var store = Evidence(clock, v, (_, _) => false);
        var package = PackageAssessment.Queue("Debian:13", "openssl", "1");
        package.RecordAssessment(1, 1);
        db.AddRange(package, PackageVulnerabilityMatch.Create(package.Id, v.Id),
            new InstalledPackage(host.Id, "openssl", "1", "dpkg"));
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        receipt.RecordOperatingSystem(clock.Now, systemChanged: true);
        receipt.Record(clock.Now, true, PackageScan.Legacy);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Simulate the previous server changing the release and clearing the
        // fields it knows. It cannot clear LegacyPackagesUtc.
        clock.Now += KevExposureRefresh.Interval;
        var nextHost = await db.Hosts.SingleAsync();
        db.Entry(nextHost).Property(h => h.OperatingSystemVersionId).CurrentValue = "13";
        receipt = await db.SoftwareInventoryReceipts.SingleAsync();
        db.Entry(receipt).Property(r => r.OperatingSystemUtc).CurrentValue = clock.Now;
        db.Entry(receipt).Property(r => r.ApplicationsUtc).CurrentValue = null;
        db.Entry(receipt).Property(r => r.ApplicationsComplete).CurrentValue = null;
        Assert.NotNull(receipt.LegacyPackagesUtc);
        Assert.Empty((await Refresh(db, clock, store)).Managed());
        (await db.SoftwareInventoryReceipts.SingleAsync()).RecordOperatingSystem(clock.Now);
        Assert.Empty((await Refresh(db, clock, store)).Managed());
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, PackageScan.Legacy);
        Assert.Equal("osv-observed", Assert.Single((await Refresh(db, clock, store)).Managed()).EvidenceSource);
    }

    [Theory]
    [InlineData("recent")]
    [InlineData("stale")]
    [InlineData("failed")]
    [InlineData("future")]
    [InlineData("wrong-source")]
    [InlineData("changed-system")]
    [InlineData("downgraded")]
    [InlineData("missing-os")]
    [InlineData("no-receipt")]
    public async Task LegacyDpkgCanOnlyContributeCurrentPositiveSourceVersionEvidence(string scenario)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var first = clock.Now.AddDays(-4);
        var store = Evidence(clock, v, (_, _) => false);
        var package = PackageAssessment.Queue("Debian:12", "openssl", "3.0.1-1");
        package.RecordAssessment(1, 1);
        db.AddRange(package, PackageVulnerabilityMatch.Create(package.Id, v.Id),
            new InstalledPackage(host.Id, "openssl", "3.0.1-1", scenario == "wrong-source" ? "rpm" : "dpkg"),
            Earlier(host, v, first, "openssl", "osv"));
        var receipt = db.SoftwareInventoryReceipts.Local.Single();
        if (scenario == "no-receipt") db.Remove(receipt);
        else
        {
            if (scenario != "downgraded") receipt.RecordOperatingSystem(clock.Now, systemChanged: true);
            receipt.Record(clock.Now.AddHours(scenario switch { "future" => 1, "stale" => -25, _ => 0 }),
                true, PackageScan.Legacy);
            if (scenario == "failed") receipt.Record(clock.Now, true, PackageScan.Incomplete);
            if (scenario == "changed-system") receipt.RecordOperatingSystem(clock.Now, systemChanged: true);
            if (scenario == "missing-os") receipt.RecordOperatingSystem(null);
        }
        var reading = await Refresh(db, clock, store);
        Assert.True(reading.Refresh.Coverage!.Partial);
        Assert.Equal(0, reading.Refresh.Coverage.AssessedPackages);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        if (scenario == "recent")
        {
            var detected = Assert.Single(reading.Managed());
            Assert.Equal("osv-observed", detected.EvidenceSource);
            Assert.Equal(first, detected.FoundAt);
            Assert.Null(Assert.Single(detected.Products!).MappingId);
        }
        else
        {
            Assert.Empty(reading.Managed());
            Assert.Equal(1, reading.Refresh.Coverage.HeldFindings);
        }

        // A changed or missing package in a legacy report is never a confirmed fix.
        db.Remove(await db.InstalledPackages.SingleAsync());
        var missing = await Refresh(db, clock, store);
        Assert.Empty(missing.Managed());
        Assert.Equal(1, missing.Refresh.Coverage!.HeldFindings);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        var recovered = await db.SoftwareInventoryReceipts.SingleOrDefaultAsync();
        if (recovered == null) db.Add(recovered = new SoftwareInventoryReceipt(host.Id));
        recovered.RecordOperatingSystem(clock.Now);
        recovered.Record(clock.Now, true, PackageScan.Complete);
        await Refresh(db, clock, store);
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task ReviewPinsGapsToTheGenerationAndKeepsTheRegisterSeparateFromDetections()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        var clock = new Clock();
        var store = Evidence(clock, v, (p, _) => p.Product == "chrome");
        var other = new Host("new-registration", "SERIAL-1", "macOS 15.0");
        var removed = new Host("removed", "SERIAL-2", "macOS 15.0");
        removed.RequestRemoval();
        var register = AssetRegisterSettings.Create(true, "https://example.test/devices", null, null);
        register.RecordPull(AssetRegisterSettings.StatusOk, 3, clock.Now);
        AssetRecord Asset(string serial, string status) => AssetRecord.Create(serial,
            new AssetFacts(null, status, null, null, null, null, null, null, null, null, null, null, null), clock.Now);
        db.AddRange(register, Asset("serial-1", "In use"), Asset("serial-2", "In use - Loan"), Asset("serial-3", "Retired"),
            other, removed, new InstalledApplication(host.Id, "Unknown application", "3"),
            new InstalledApplication(host.Id, "Google Chrome", "1"),
            Earlier(other, v, clock.Now.AddDays(-4), "Google Chrome"));
        var reading = await Refresh(db, clock, store);
        var gaps = await Review(db, clock);
        Assert.True(gaps.Available);
        Assert.True(gaps.RegisterCurrent);
        Assert.Equal(reading.Refresh.SyncedAtUtc, gaps.SyncedAtUtc);
        Assert.Equal(2, gaps.Items.Count);
        var missing = Assert.Single(gaps.Items, g => g.HostId == null);
        Assert.Equal("SERIAL-2", missing.Serial);
        Assert.Equal("missing_agent", Assert.Single(missing.Reasons));
        var identified = Assert.Single(gaps.Items, g => g.HostId != null);
        Assert.Equal("SERIAL-1", identified.Serial);
        Assert.Equal(0, identified.HeldFindings);
        Assert.Empty(identified.CandidateCves);
        Assert.Contains("unmapped", identified.Reasons);
        Assert.Contains("Unknown application", identified.Examples);
        var published = await new GetIntegrationKevFindingsQueryHandler(Repo(db, store), clock).Handle(new(), Ct);
        Assert.Equal(1, published.Coverage!.ManagedDevices);
        Assert.Single(published.Findings);
        var json = System.Text.Json.JsonSerializer.Serialize(published);
        Assert.DoesNotContain("SERIAL-2", json);
        Assert.DoesNotContain("Unknown application", json);

        (await db.AssetRegisterSettings.SingleAsync()).RecordPull(AssetRegisterSettings.StatusOk, 4, clock.Now);
        await db.SaveChangesAsync();
        var incomplete = await Review(db, clock);
        Assert.False(incomplete.RegisterCurrent);
        Assert.NotNull(Assert.Single(incomplete.Items).HostId);
        var review = await db.KevCoverageReviews.SingleAsync();
        review.Record(clock.Now.AddMinutes(-30), []);
        await db.SaveChangesAsync();
        var mismatched = await Review(db, clock);
        Assert.False(mismatched.Available);
        Assert.Empty(mismatched.Items);
        await Refresh(db, clock, store);
        clock.Now = clock.Now.AddHours(1);
        Assert.False((await Review(db, clock)).Available);
    }
}
