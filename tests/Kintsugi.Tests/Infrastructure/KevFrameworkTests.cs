using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.UpdateDownloads.Commands.ReportUpdateDownloads;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace Kintsugi.Tests.Infrastructure;

public partial class KevExposureRepositoryTests
{
    private const string FrameworkTitle = "2024-01 .NET Framework Security Update (KB5137282)";
    private const string FrameworkBuild = "26100.1200";
    private const string FrameworkRelease = "windows_11_24h2";

    private static KevEvidenceStore FrameworkStore(Clock clock, Vulnerability v, string scenario = "")
    {
        var fix = new WindowsFrameworkFix(FrameworkRelease, "KB5137282", new DateOnly(2024, 1, 1));
        return WindowsStore(clock, v, new(v.CveId, [], true)
        {
            FrameworkIncomplete = scenario == "incomplete",
            FrameworkFixes = scenario switch
            {
                "wrong-release" => [fix with { SubjectKey = "windows_11_25h2" }],
                "revised" => [fix with { Kb = "KB5137299" }],
                "ambiguous" => [fix, fix with { Kb = "KB5137299" }],
                _ => [fix]
            }
        });
    }

    private static async Task AddFrameworkConfirmation(ApplicationDbContext db, Clock clock, string id, string scenario)
    {
        var host = await db.Hosts.SingleAsync();
        var now = clock.Now;
        var install = now.AddMinutes(scenario == "predates-detection" ? -20 : -8);
        var boot = now.AddMinutes(-5);
        var registration = now.AddMinutes(-2);
        var scan = registration.AddSeconds(-30);
        var report = registration.AddSeconds(30);
        if (scenario == "late-report") registration = now.AddMinutes(-10);
        if (scenario == "stale") registration = now.AddDays(-1);
        if (scenario == "stale-scan") scan = registration.AddMinutes(-6);
        if (scenario == "future-scan") scan = registration.AddMinutes(1);
        if (scenario == "future-report") report = now.AddMinutes(1);
        if (scenario == "earlier-report") report = registration.AddSeconds(-1);
        var receipt = await db.SoftwareInventoryReceipts.SingleAsync();
        receipt.RecordOperatingSystem(registration);
        if (scenario == "rollback")
            db.Entry(receipt).Property(r => r.OperatingSystemEvidenceUtc).CurrentValue = registration.AddMinutes(-1);
        db.Entry(host).Property(h => h.OperatingSystemUpdateAvailable).CurrentValue = scenario == "update-pending";
        if (scenario == "unreported") db.Entry(host).Property(h => h.OperatingSystemUpdateAvailable).CurrentValue = null;
        host.RecordLastBoot(scenario == "no-reboot" ? install : boot, now);
        host.RecordRestartState(scenario == "reboot-pending", null, now);
        host.RecordWindowsUpdate(new(Scan: new(scan, scenario == "scan-failed" ? 3 : 2, scenario == "nonempty-scan" ? 1 : 0)));
        db.RemoveRange(await db.HostUpdateDownloads.ToListAsync());
        if (scenario == "other-offer")
            db.Add(HostUpdateDownload.Create(host.Id, Guid.NewGuid().ToString(), "Another update", UpdateDownloadState.Ready, null, scan));
        if (scenario == "reoffer")
            db.Add(HostUpdateDownload.Create(host.Id, id, FrameworkTitle, UpdateDownloadState.Ready, null, scan));

        var entry = HostUpdateHistoryEntry.Create(host.Id, install,
            scenario switch { "different-id" => Guid.NewGuid().ToString(), "no-id" => null, _ => id.ToUpperInvariant() },
            scenario == "month" ? FrameworkTitle.Replace("2024-01", "2024-02") : FrameworkTitle,
            UpdateHistoryOperation.Install,
            scenario == "partial" ? UpdateHistoryResult.SucceededWithErrors : UpdateHistoryResult.Succeeded, null,
            scenario switch { "history-only" => null, "wrong-build" => "26100.1300", _ => FrameworkBuild });
        db.Add(entry);
        db.Entry(entry).Property(e => e.CreatedAtUtc).CurrentValue = report;
        if (scenario is "uninstall" or "conflicting" or "other-framework" or "tie")
            db.Add(HostUpdateHistoryEntry.Create(host.Id, scenario == "tie" ? install : install.AddSeconds(1),
                scenario == "other-framework" ? Guid.NewGuid().ToString() : id,
                scenario == "other-framework" ? ".NET Framework repair" : "Changed update name",
                scenario == "uninstall" ? UpdateHistoryOperation.Uninstall : UpdateHistoryOperation.Install,
                UpdateHistoryResult.Succeeded, null));
    }

    [Theory]
    [InlineData("confirmed")]
    [InlineData("legacy")]
    [Trait("Category", "KevPostgreSql")]
    public async Task DirectFrameworkConfirmationIsReversibleAndCannotResetTheDetectionClock(string scenario)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock { Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60) };
        var store = FrameworkStore(clock, v);
        var id = Guid.NewGuid().ToString();
        var offered = clock.Now.AddMinutes(-1);
        db.Add(HostUpdateDownload.Create(host.Id, id, FrameworkTitle, UpdateDownloadState.Ready, null, offered));
        var original = Assert.Single((await Refresh(db, clock, store)).Managed());
        var product = Assert.Single(original.Products!);
        Assert.Equal(new FrameworkUpdate(Guid.Parse(id), FrameworkRelease, offered), product.FrameworkOffer);
        Assert.Null(product.MappingId);
        Assert.False(product.OperatingSystem);
        // A second read of the same pending offer can be later than the actual installation.
        Assert.Equal(original.FoundAt, Assert.Single((await Refresh(db, clock, store)).Managed()).FoundAt);
        if (scenario == "legacy")
        {
            var old = await db.HostKevExposures.SingleAsync();
            old.Seen(old.LastSeenUtc, product.Product, product.Version, evidenceSource: product.Source,
                kb: product.Kb, products: [product with { FrameworkOffer = null }]);
        }
        await AddFrameworkConfirmation(db, clock, id, scenario);
        var repaired = await Refresh(db, clock, store);
        Assert.Empty(repaired.Managed());
        Assert.Equal(0, repaired.Refresh.Coverage!.HeldFindings);
        var retained = await db.HostKevExposures.SingleAsync();
        Assert.Equal(repaired.Refresh.SyncedAtUtc, retained.FrameworkConfirmedUtc);
        Assert.Equal(original.FoundAt, retained.FirstSeenUtc);
        Assert.Equal(original.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        var review = await Review(db, clock);
        Assert.True(review.Available);
        Assert.DoesNotContain(review.Items, x => x.Reasons.Contains("framework_evidence") || x.HeldFindings > 0);
        Assert.True(repaired.Refresh.Coverage.Partial);
        Assert.Empty(await db.ForcedPatchRuns.ToListAsync());

        // A later generation must earn its own confirmation. Losing the history
        // holds the original offer without publishing it as a new observation.
        Assert.Equal(0, (await Refresh(db, clock, store)).Refresh.Coverage!.HeldFindings);
        db.RemoveRange(await db.HostUpdateHistory.ToListAsync());
        var lost = await Refresh(db, clock, store);
        Assert.Empty(lost.Managed());
        Assert.Equal(1, lost.Refresh.Coverage!.HeldFindings);
        Assert.Equal(retained.LastSeenUtc, (await db.HostKevExposures.SingleAsync()).LastSeenUtc);
        Assert.Contains((await Review(db, clock)).Items, x => x.HeldFindings == 1 && x.Reasons.Contains("framework_evidence"));
        db.Add(HostUpdateDownload.Create(host.Id, id, FrameworkTitle, UpdateDownloadState.Ready, null, clock.Now));
        var reopened = Assert.Single((await Refresh(db, clock, store)).Managed());
        Assert.Equal(original.FoundAt, reopened.FoundAt);
        Assert.Null((await db.HostKevExposures.SingleAsync()).FrameworkConfirmedUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "KevPostgreSql")]
    public async Task ReofferedFrameworkUpdateInvalidatesAnEarlierInstallEvenBetweenReadings(bool reconcileWhilePending)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock { Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60) };
        var store = FrameworkStore(clock, v);
        var id = Guid.NewGuid().ToString();
        db.Add(HostUpdateDownload.Create(host.Id, id, FrameworkTitle, UpdateDownloadState.Ready, null, clock.Now));
        var original = Assert.Single((await Refresh(db, clock, store)).Managed());
        clock.Now += KevExposureRefresh.Interval;
        await AddFrameworkConfirmation(db, clock, id, "reoffer");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        if (reconcileWhilePending)
        {
            var conflict = await Refresh(db, clock, store);
            Assert.Empty(conflict.Managed());
            Assert.Equal(1, conflict.Refresh.Coverage!.HeldFindings);
        }
        var offered = (await db.HostUpdateDownloads.SingleAsync()).LastReportedUtc;
        var report = new ReportUpdateDownloadsCommandHandler(new HostRepository(db), new HostUpdateDownloadRepository(db),
            Mock.Of<IPatchFailureRepository>(), Mock.Of<IForcedPatchRunRepository>(), Mock.Of<IHostEventRecorder>(), db);
        await report.Handle(new(host.SerialNumber, []), Ct);
        Assert.Equal(offered, (await db.Hosts.AsNoTracking().SingleAsync()).LastFrameworkOfferUtc);
        var reading = await Refresh(db, clock, store);
        Assert.Empty(reading.Managed());
        Assert.Equal(1, reading.Refresh.Coverage!.HeldFindings);
        Assert.Contains((await Review(db, clock)).Items, x => x.Reasons.Contains("framework_evidence"));
        Assert.Equal(original.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        Assert.Equal(original.FoundAt, (await db.HostKevExposures.SingleAsync()).LastSeenUtc);
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task ReplacementFrameworkOfferRetainsTheOriginalIdentityOnAFullyAssessedHost()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock { Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60) };
        db.SoftwareInventoryReceipts.Local.Single().Record(clock.Now, true, allUserProfilesScanned: true);
        var store = WindowsStore(clock, v, new(v.CveId,
            [new(FrameworkRelease, "x64", new Version(10, 0, 26100, 1100), "KB1122334"),
             new(FrameworkRelease, "arm64", new Version(10, 0, 26100, 1100), "KB1122334")], false)
        {
            FrameworkFixes = [new(FrameworkRelease, "KB5137282", new DateOnly(2024, 1, 1))]
        });
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        db.Add(HostUpdateDownload.Create(host.Id, first.ToString(), FrameworkTitle, UpdateDownloadState.Ready, null, clock.Now));
        var original = Assert.Single((await Refresh(db, clock, store)).Managed());
        db.Remove(await db.HostUpdateDownloads.SingleAsync());
        db.Add(HostUpdateDownload.Create(host.Id, second.ToString(), FrameworkTitle, UpdateDownloadState.Ready, null, clock.Now));
        var reading = await Refresh(db, clock, store);
        Assert.False(reading.Refresh.Coverage!.Partial);
        var current = Assert.Single(reading.Managed());
        Assert.Equal(original.FoundAt, current.FoundAt);
        Assert.Equal(second, Assert.Single(current.Products!).FrameworkOffer!.UpdateId);
        var row = await db.HostKevExposures.SingleAsync();
        var products = System.Text.Json.JsonSerializer.Deserialize<KevProductEvidence[]>(row.ProductsJson!)!;
        Assert.Equal(first, Assert.Single(products, p => p.Held).FrameworkOffer!.UpdateId);
        Assert.Equal(second, Assert.Single(products, p => !p.Held).FrameworkOffer!.UpdateId);
    }

    [Theory]
    [InlineData("history-only")]
    [InlineData("no-reboot")]
    [InlineData("reboot-pending")]
    [InlineData("different-id")]
    [InlineData("no-id")]
    [InlineData("wrong-release")]
    [InlineData("wrong-build")]
    [InlineData("month")]
    [InlineData("partial")]
    [InlineData("uninstall")]
    [InlineData("conflicting")]
    [InlineData("other-framework")]
    [InlineData("tie")]
    [InlineData("rollback")]
    [InlineData("stale")]
    [InlineData("stale-scan")]
    [InlineData("future-scan")]
    [InlineData("future-report")]
    [InlineData("earlier-report")]
    [InlineData("late-report")]
    [InlineData("scan-failed")]
    [InlineData("unreported")]
    [InlineData("nonempty-scan")]
    [InlineData("update-pending")]
    [InlineData("reoffer")]
    [InlineData("other-offer")]
    [InlineData("revised")]
    [InlineData("ambiguous")]
    [InlineData("incomplete")]
    [InlineData("predates-detection")]
    [InlineData("repeated-after-install")]
    [InlineData("other-identity")]
    public async Task UnverifiedFrameworkInstallKeepsTheOriginalDetectionClock(string scenario)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var id = Guid.NewGuid().ToString();
        db.Add(HostUpdateDownload.Create(host.Id, id, FrameworkTitle, UpdateDownloadState.Ready, null, clock.Now));
        var original = Assert.Single((await Refresh(db, clock, FrameworkStore(clock, v))).Managed());
        if (scenario is "repeated-after-install" or "other-identity")
        {
            var previous = await db.HostUpdateDownloads.SingleAsync();
            if (scenario == "other-identity")
            {
                db.Remove(previous);
                id = Guid.NewGuid().ToString();
                db.Add(HostUpdateDownload.Create(host.Id, id, FrameworkTitle, UpdateDownloadState.Ready, null, original.FoundAt));
            }
            else previous.Report(FrameworkTitle, UpdateDownloadState.Ready, null, clock.Now);
            var latest = Assert.Single((await Refresh(db, clock, FrameworkStore(clock, v))).Managed());
            Assert.Equal(original.FoundAt, latest.FoundAt);
            Assert.Equal(Guid.Parse(id), Assert.Single(latest.Products!).FrameworkOffer!.UpdateId);
            var json = (await db.HostKevExposures.SingleAsync()).ProductsJson!;
            var evidence = System.Text.Json.JsonSerializer.Deserialize<KevProductEvidence[]>(json)!;
            Assert.Single(evidence, p => !p.Held);
            if (scenario == "other-identity")
                Assert.Equal(Assert.Single(original.Products!).FrameworkOffer, Assert.Single(evidence, p => p.Held).FrameworkOffer);
            else Assert.Single(evidence);
        }
        else clock.Now += KevExposureRefresh.Interval;
        await AddFrameworkConfirmation(db, clock, id, scenario);
        var reading = await Refresh(db, clock, FrameworkStore(clock, v, scenario));
        Assert.Empty(reading.Managed());
        Assert.Equal(1, reading.Refresh.Coverage!.HeldFindings);
        Assert.Equal(original.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        Assert.Equal(original.FoundAt, (await db.HostKevExposures.SingleAsync()).FirstSeenUtc);
        Assert.Contains((await Review(db, clock)).Items, x => x.Reasons.Contains("framework_evidence"));
    }

    [Fact]
    [Trait("Category", "KevPostgreSql")]
    public async Task ConfirmedFrameworkEvidenceCannotResolveAnotherInstallationAndCisaWithdrawalStillRetiresTheClock()
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock { Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60) };
        var store = FrameworkStore(clock, v);
        var id = Guid.NewGuid().ToString();
        db.Add(HostUpdateDownload.Create(host.Id, id, FrameworkTitle, UpdateDownloadState.Ready, null, clock.Now));
        var original = Assert.Single((await Refresh(db, clock, store)).Managed());
        clock.Now += KevExposureRefresh.Interval;
        await AddFrameworkConfirmation(db, clock, id, "confirmed");
        var row = await db.HostKevExposures.SingleAsync();
        var framework = Assert.Single(original.Products!);
        row.Seen(row.LastSeenUtc, framework.Product, framework.Version, evidenceSource: framework.Source,
            kb: framework.Kb, products: [framework, new("Other product", "1", "nvd-kev", null, null, false, null, null, Held: true)]);
        var mixed = await Refresh(db, clock, store);
        Assert.Equal(1, mixed.Refresh.Coverage!.HeldFindings);
        Assert.Null((await db.HostKevExposures.SingleAsync()).FrameworkConfirmedUtc);
        Assert.Equal(original.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);

        (await db.Vulnerabilities.SingleAsync()).ClearKevEntry();
        var remaining = Vulnerability.Create("CVE-2024-1234");
        remaining.ApplyKevEntry(clock.Now.AddDays(-1), null, false, null, null);
        db.Add(remaining);
        var withdrawn = await Refresh(db, clock, Evidence(clock, remaining, (_, _) => false));
        Assert.Empty(withdrawn.Managed());
        Assert.Equal(0, withdrawn.Refresh.Coverage!.HeldFindings);
        Assert.Empty(await db.HostKevExposures.ToListAsync());
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
    }

    [Fact]
    public async Task FrameworkConfirmationExpiresEvenIfTheOldReportIsStillStored()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var store = FrameworkStore(clock, v);
        var id = Guid.NewGuid().ToString();
        db.Add(HostUpdateDownload.Create(host.Id, id, FrameworkTitle, UpdateDownloadState.Ready, null, clock.Now));
        var original = Assert.Single((await Refresh(db, clock, store)).Managed());
        clock.Now += KevExposureRefresh.Interval;
        await AddFrameworkConfirmation(db, clock, id, "confirmed");
        var repaired = await Refresh(db, clock, store);
        Assert.Equal(0, repaired.Refresh.Coverage!.HeldFindings);
        Assert.Equal(repaired.Refresh.SyncedAtUtc, (await db.HostKevExposures.SingleAsync()).FrameworkConfirmedUtc);
        clock.Now = (await db.Hosts.SingleAsync()).WuScanAtUtc!.Value.AddHours(24);
        var settings = await db.VulnerabilitySettings.SingleAsync();
        db.Entry(settings).Property(s => s.KevRefreshedUtc).CurrentValue = clock.Now;
        db.Entry(settings).Property(s => s.KevValidatedUtc).CurrentValue = clock.Now;
        var expired = await Refresh(db, clock, FrameworkStore(clock, v));
        Assert.Equal(1, expired.Refresh.Coverage!.HeldFindings);
        Assert.Empty(expired.Managed());
        Assert.Equal(FrameworkBuild, (await db.HostUpdateHistory.SingleAsync()).InstalledOnBuild);
        Assert.Equal(original.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
        Assert.Contains((await Review(db, clock)).Items, x => x.HeldFindings == 1);
    }

    [Fact]
    public async Task AConfirmedFrameworkFixResolvesTheCoverageGapWithoutCountingTheOsAsChecked()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var store = FrameworkStore(clock, v);
        await db.SaveChangesAsync();
        await AddFrameworkConfirmation(db, clock, Guid.NewGuid().ToString(), "confirmed");
        var reading = await Refresh(db, clock, store);
        Assert.Empty(reading.Managed());
        Assert.Equal(0, reading.Refresh.Coverage!.HeldFindings);
        Assert.Equal(1, reading.Refresh.Coverage.AssessedDevices);
        Assert.Equal(0, reading.Refresh.Coverage.AssessedOperatingSystems);
        Assert.DoesNotContain((await Review(db, clock)).Items, x => x.Reasons.Contains("framework_evidence"));
        db.RemoveRange(await db.HostUpdateHistory.ToListAsync());
        var without = await Refresh(db, clock, store);
        Assert.Empty(without.Managed());
        Assert.Contains((await Review(db, clock)).Items, x => x.Reasons.Contains("framework_evidence"));
    }
}
