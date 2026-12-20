using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.Tests.Infrastructure;

// Vendor evidence for products NVD cannot match: Edge for Chromium CVEs (Microsoft's own fixed
// version) and Citrix Receiver, whose NVD rule lists only the fixed build. The December 2026
// comparison found both on devices Falcon flagged and Kintsugi did not.
public partial class KevExposureRepositoryTests
{
    private static KevEvidenceStore EdgeStore(Clock clock, Vulnerability v, params WindowsEdgeFix[] fixes)
    {
        v.ApplyKevEntry(clock.Now.AddDays(-5), null, false, null, null, "Google", "Chromium");
        var store = new KevEvidenceStore();
        store.Publish(new(new AdvisoryIndex(v.CveId, (_, _) => null), clock.Now,
            new WindowsKevEvidence([v.CveId], [new WindowsKevAdvisory(v.CveId, [], true) { EdgeFixes = [.. fixes] }]),
            clock.Now));
        return store;
    }

    [Fact]
    public async Task AnEdgeBelowMicrosoftsFixIsAffectedButWebView2DoesNotBorrowEdgesEvidence()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        db.AddRange(new InstalledApplication(host.Id, "Microsoft Edge", "140.0.3485.66", publisher: "Microsoft Corporation"),
            new InstalledApplication(host.Id, "Microsoft Edge WebView2 Runtime", "140.0.3485.66", publisher: "Microsoft Corporation"));
        var reading = await Refresh(db, clock, EdgeStore(clock, v, new WindowsEdgeFix("stable", new Version(140, 0, 3485, 81))));
        var finding = Assert.Single(reading.Managed());
        Assert.Equal(v.CveId, finding.Cve);
        Assert.Equal("msrc-edge", finding.EvidenceSource);
        var product = Assert.Single(finding.Products!);
        Assert.Equal("Microsoft Edge", product.Product);
        Assert.Equal("140.0.3485.81", product.FixedVersion);
        Assert.Null(product.MappingId);
    }

    [Theory]
    [InlineData("156.0.4314.42", true)]   // below both channels' fixes
    [InlineData("156.0.4320.1", false)]   // fixed on Extended Stable, not on Stable: channel unknown
    [InlineData("157.0.4341.46", false)]  // at every fix
    [InlineData("not.a.version", false)]
    public async Task EdgeIsAffectedOnlyBelowEveryChannelsFix(string version, bool affected)
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        db.Add(new InstalledApplication(host.Id, "Microsoft Edge", version));
        var reading = await Refresh(db, clock, EdgeStore(clock, v,
            new WindowsEdgeFix("stable", new Version(157, 0, 4341, 46)), new WindowsEdgeFix("extended", new Version(156, 0, 4314, 80))));
        Assert.Equal(affected, reading.Managed().Any());
    }

    [Fact]
    public async Task AnEarlierEdgeFindingIsHeldNotClosedWhenTheChannelIsUnknown()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var app = new InstalledApplication(host.Id, "Microsoft Edge", "156.0.4314.42");
        db.Add(app);
        var store = EdgeStore(clock, v, new WindowsEdgeFix("stable", new Version(157, 0, 4341, 46)), new WindowsEdgeFix("extended", new Version(156, 0, 4314, 80)));
        var first = Assert.Single((await Refresh(db, clock, store)).Managed());
        var tracked = await db.InstalledApplications.FindAsync(app.Id);
        db.Entry(tracked!).Property(a => a.Version).CurrentValue = "156.0.4320.1";
        var held = await Refresh(db, clock, store);
        Assert.Empty(held.Managed());
        Assert.Equal(1, held.Refresh.Coverage!.HeldFindings);
        db.Entry((await db.InstalledApplications.FindAsync(app.Id))!).Property(a => a.Version).CurrentValue = "156.0.4314.42";
        Assert.Equal(first.FoundAt, Assert.Single((await Refresh(db, clock, store)).Managed()).FoundAt);
    }

    [Theory]
    [InlineData("Citrix Receiver 4.8", "14.8.0.1010", "Citrix Systems, Inc.", true)]
    [InlineData("Citrix Receiver", "14.7.0.13011", null, true)]
    [InlineData("Citrix Receiver 4.9", "14.9.6001.1", "Citrix Systems, Inc.", false)]
    [InlineData("Citrix Receiver 4.8", "14.8.0.1010", "Someone Else", false)]
    [InlineData("Citrix Receiver Updater", "14.8.0.1010", "Citrix Systems, Inc.", false)]
    public async Task CitrixsBulletinDecidesReceiverWhereNvdListsOnlyTheFixedBuild(
        string title, string version, string? publisher, bool affected)
    {
        await using var db = Context();
        var (host, _) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var v = Vulnerability.Create(KevVendorBulletins.CitrixReceiverCve);
        v.ApplyKevEntry(clock.Now.AddDays(-5), null, false, null, null, "Citrix", "Workspace Application and Receiver for Windows");
        db.AddRange(v, new InstalledApplication(host.Id, title, version, publisher: publisher));
        var store = new KevEvidenceStore();
        // NVD's literal answer for every Receiver version is "not affected".
        store.Publish(new(new AdvisoryIndex(v.CveId, (_, _) => false), clock.Now, null, null));
        var reading = await Refresh(db, clock, store);
        var finding = reading.Managed().SingleOrDefault(f => f.Cve == v.CveId);
        Assert.Equal(affected, finding != null);
        if (finding != null)
        {
            Assert.Equal("vendor-kev", finding.EvidenceSource);
            Assert.Null(Assert.Single(finding.Products!).MappingId);
        }
    }

    // CodeRabbit on #493: NVD's literal "not affected" for Receiver 4.9 must not close a finding
    // the bulletin made on 4.8. The bulletin's own "undecided" replaces it.
    [Fact]
    public async Task UpgradingReceiverTo49KeepsTheBulletinFindingHeldWithItsClock()
    {
        await using var db = Context();
        var (host, _) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        var v = Vulnerability.Create(KevVendorBulletins.CitrixReceiverCve);
        v.ApplyKevEntry(clock.Now.AddDays(-5), null, false, null, null, "Citrix", "Workspace Application and Receiver for Windows");
        var app = new InstalledApplication(host.Id, "Citrix Receiver", "14.8.0.1010", publisher: "Citrix Systems, Inc.");
        db.AddRange(v, app);
        var store = new KevEvidenceStore();
        store.Publish(new(new AdvisoryIndex(v.CveId, (_, _) => false), clock.Now, null, null));
        var first = Assert.Single((await Refresh(db, clock, store)).Managed());

        (await db.InstalledApplications.SingleAsync(a => a.Id == app.Id)).UpdateVersion("14.9.6001.1");
        var held = await Refresh(db, clock, store);
        Assert.Empty(held.Managed());
        Assert.Equal(1, held.Refresh.Coverage!.HeldFindings);
        Assert.Equal(first.FoundAt, (await db.HostKevExposures.SingleAsync()).FirstSeenUtc);
        Assert.Equal(first.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);

        (await db.InstalledApplications.SingleAsync(a => a.Id == app.Id)).UpdateVersion("14.8.0.1010");
        Assert.Equal(first.FoundAt, Assert.Single((await Refresh(db, clock, store)).Managed()).FoundAt);
    }

    // CodeRabbit on #493: a finding from a running browser build is closed only by a running-browser read
    // that completed. A failed read, or an older agent, keeps it held with its original clock.
    [Fact]
    public async Task ARunningBrowserFindingClosesOnlyAfterACompleteReadShowsTheRestart()
    {
        await using var db = Context();
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        var clock = new Clock();
        v.ApplyKevEntry(clock.Now.AddDays(-5), null, false, null, null, "Google", "Chromium");
        db.Add(new InstalledApplication(host.Id, "Google Chrome", "159.0.8154.108", publisher: "Google LLC"));
        const string staleBuild = "156.0.8078.80";
        void Report(bool? complete, bool running) =>
            db.SoftwareInventoryReceipts.Local.Single().Record(clock.Now, true, PackageScan.Omitted,
                running ? [new("Google Chrome", staleBuild, false, "Google LLC", Running: true)] : [], true,
                runningBrowsersComplete: complete);
        var store = await WithApplications(clock, RuleBefore(v.CveId, "157.0.8103.50", "google:chrome"));

        Report(true, running: true);
        var first = Assert.Single((await Refresh(db, clock, store)).Managed());
        Assert.Equal(staleBuild, first.Version);
        Assert.True(Assert.Single(first.Products!).RunningBrowser);

        // The process read failed, so the build is missing from an otherwise complete inventory.
        foreach (var unknown in new bool?[] { false, null })
        {
            await db.SoftwareInventoryReceipts.LoadAsync();
            Report(unknown, running: false);
            var held = await Refresh(db, clock, store);
            Assert.Empty(held.Managed());
            Assert.Equal(1, held.Refresh.Coverage!.HeldFindings);
            Assert.Equal(first.FoundAt, (await db.HostKevExposures.SingleAsync()).FirstSeenUtc);
            Assert.Equal(first.FoundAt, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
            Assert.Contains("running_browser", Assert.Single((await Review(db, clock)).Items).Reasons);
        }

        // Still running the old build on the next complete read: the original clock.
        await db.SoftwareInventoryReceipts.LoadAsync();
        Report(true, running: true);
        Assert.Equal(first.FoundAt, Assert.Single((await Refresh(db, clock, store)).Managed()).FoundAt);

        // A complete read after the browser restarted on the fixed build closes it.
        await db.SoftwareInventoryReceipts.LoadAsync();
        Report(true, running: false);
        Assert.Empty((await Refresh(db, clock, store)).Managed());
        Assert.Empty(await db.HostKevExposures.ToListAsync());
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
    }
}
