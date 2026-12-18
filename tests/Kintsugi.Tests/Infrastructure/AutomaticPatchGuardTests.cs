using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.Vulnerabilities.Commands.PatchKnownExploited;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.Tests.Infrastructure;

public partial class KevExposureRepositoryTests
{
    [Theory]
    [InlineData("verified", true)]
    [InlineData("48-hours", false)]
    [InlineData("disabled", false)]
    [InlineData("no-receipt", false)]
    [InlineData("old-inventory", false)]
    [InlineData("failed-inventory", false)]
    [InlineData("no-range", false)]
    [InlineData("still-affected", false)]
    [InlineData("ambiguous", false)]
    [InlineData("unverified", false)]
    [InlineData("stale", false)]
    [InlineData("failed", false)]
    [InlineData("unsigned", false)]
    [InlineData("per-user", false)]
    [InlineData("unconfirmed", false)]
    [InlineData("component", false)]
    [InlineData("override", false)]
    [InlineData("withdrawn", false)]
    [InlineData("no-ledger", false)]
    [InlineData("held", false)]
    [InlineData("different-version", false)]
    [InlineData("different-product", false)]
    [InlineData("expired", false)]
    [InlineData("different-catalogue", false)]
    [InlineData("adjacent-catalogue", false)]
    public async Task AutomaticPatchRequiresCurrentIndependentProofAtScheduling(string scenario, bool approved)
    {
        await using var db = Context();
        await VerifyAutomaticGuard(db, scenario, approved);
    }

    [PostgreSqlFact]
    [Trait("Category", "KevPostgreSql")]
    public async Task AutomaticPatchCanOnlyBeCollectedWhileTheSignedFixIsStillOffered()
    {
        await using var db = new ApplicationDbContext(PostgreSqlOptions().Options);
        await db.Database.MigrateAsync();
        await VerifyAutomaticGuard(db, "verified", true);
    }

    private static async Task VerifyAutomaticGuard(ApplicationDbContext db, string scenario, bool approved)
    {
        var name = scenario == "component" ? "Mozilla Maintenance Service" : "Browser";
        const string platform = PlatformBucket.MacOs;
        const string requester = PatchKnownExploitedCommand.Requester;
        const string version = "1.0";
        var target = scenario switch { "still-affected" => "1.1", "ambiguous" => "2.0-beta", _ => "2.0" };
        var settings = VulnerabilitySettings.Create(scenario != "disabled", null, null, null, null);
        // Linux can supply fractions of a microsecond while some test hosts cannot.
        // Exercise the JSONB/timestamptz comparison with the same precision everywhere.
        var received = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddTicks(7);
        settings.RecordKevRefresh("2026.01.12", received);
        Assert.Equal(received.AddTicks(-7), settings.KevRefreshedUtc);
        var v = Vulnerability.Create("CVE-2026-12345");
        if (scenario != "withdrawn") v.ApplyKevEntry(DateTimeOffset.UtcNow.AddYears(-1), null, false, null, null);
        var host = new Host("synthetic", "TEST-01", "macOS 15.0");
        host.RecordHeartbeat(HostStatus.Online);
        var clock = new Clock();
        var now = clock.Now;
        var app = new InstalledApplication(host.Id, name, version, "org.example.browser");
        var a = Assess(db, CpeMapping.Normalize(name), version, confirmed: scenario != "unconfirmed");
        if (scenario == "component")
        {
            // Simulate an existing confirmation, written before the identity guard.
            var mapping = db.CpeMappings.Local.Single();
            db.Entry(mapping).Property(m => m.Vendor).CurrentValue = "mozilla";
            db.Entry(mapping).Property(m => m.Product).CurrentValue = "firefox";
        }
        var m = VulnerabilityMatch.Create(a.Id, v.Id);
        if (scenario == "stale")
        {
            db.Entry(a).Property(x => x.LastAssessedUtc).CurrentValue = now.AddDays(-4);
            db.Entry(a).Property(x => x.ApplicabilityCheckedUtc).CurrentValue = now.AddDays(-4);
        }
        if (scenario == "failed") a.RecordFailure("offline");
        m.RecordEvidence(scenario == "unverified" ? null : a.LastAssessedUtc, scenario == "no-range" ? null : "2.0");
        var path = UpgradePath.Create(name, platform, UpgradePathStatus.Found, target, UpgradeMethod.Script,
            null, null, null, null, null, script: "fixture", applicationIdentifier: app.ApplicationIdentifier);
        if (scenario != "unsigned") path.SetSignatures("fixture-signature", null);
        db.AddRange(host, settings, app, path, v, m);
        if (scenario == "override")
            db.Add(CveNotAffected.Record(a.CpeMappingId, v.CveId, "awaiting review", "reviewer"));
        if (scenario != "no-receipt")
        {
            var receipt = Receipt(host);
            receipt.Record(scenario == "old-inventory" ? now.AddHours(-25) : now,
                scenario != "failed-inventory", PackageScan.Omitted);
            db.Add(receipt);
        }

        var sync = scenario == "expired" ? now.AddHours(-1) : now;
        var first = now.AddHours(scenario == "48-hours" ? -48 : -49);
        var exposure = HostKevExposure.Create(host.Id, v.CveId, first);
        var product = new KevProductEvidence(name, scenario == "different-version" ? "0.9" : version, "nvd-kev",
            CpeMapping.Normalize(name), scenario == "different-product" ? Guid.NewGuid() : a.CpeMappingId,
            false, null, null, Held: scenario == "held");
        exposure.Seen(sync, name, version, products: [product]);
        var stamp = new KevExposureRefresh();
        var catalogue = settings.KevRefreshedUtc!.Value;
        stamp.Record(sync, catalogue, 1, new KevCoverage
        {
            CatalogueUtc = scenario switch
            {
                "different-catalogue" => catalogue.AddHours(-1),
                "adjacent-catalogue" => catalogue.AddTicks(-TimeSpan.TicksPerMicrosecond),
                _ => catalogue
            },
            AdvisoryUtc = sync, ManagedDevices = 1, AssessedDevices = 1
        });
        if (scenario != "no-ledger") db.AddRange(exposure, stamp);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        AutomaticPatchGuard Guard() => new(db, new UpgradePathRepository(db), Repo(db), clock);
        var status = new InstallationPatchStatus(host.Id, name, version, true, platform, scenario != "unsigned",
            scenario == "per-user", target);
        var result = await Guard().ApproveAsync(host, name, platform, requester, status, null, Ct);
        Assert.Equal(approved ? v.CveId : null, result);
        if (scenario == "component")
            Assert.Null(await Guard().ApproveAsync(host, name, platform, requester, null, v.CveId, Ct));
        // Browser updates use the vendor updater instead of a signed Kintsugi
        // script. Only the eligibility of the matching version is shared.
        if (scenario is not ("unsigned" or "per-user"))
        {
            var browser = await Guard().BrowserCvesAsync(host, name, version, target, Ct);
            Assert.Equal(approved, browser.Contains(v.CveId));
        }
        if (await Repo(db).ReadAsync(Ct) is { } reading)
        {
            var manual = approved || scenario == "48-hours";
            Assert.Equal(manual, await Guard().HasVerifiedFixAsync(host, name, platform, status, v.CveId, reading, Ct));
            if (manual)
            {
                Assert.Equal(v.CveId, await Guard().ApproveAsync(host, name, platform,
                    IAutomaticPatchGuard.ManualKevRequester, null, v.CveId, Ct));
                Assert.Null(await Guard().ApproveAsync(host, name, platform,
                    IAutomaticPatchGuard.ManualKevRequester, status, null, Ct));
            }
        }
        if (!approved) return;

        Assert.Equal(v.CveId, await Guard().ApproveAsync(host, name, platform, requester, null, v.CveId, Ct));
        Assert.Null(await Guard().ApproveAsync(host, name, platform, requester, null, "CVE-2026-9999", Ct));
        host.RecordRole(true);
        Assert.Empty(await Guard().BrowserCvesAsync(host, name, version, target, Ct));
        Assert.Null(await Guard().ApproveAsync(host, name, platform, requester, null, v.CveId, Ct));
        Assert.Equal(v.CveId, await Guard().ApproveAsync(host, name, platform,
            IAutomaticPatchGuard.ManualKevRequester, null, v.CveId, Ct));
        host.RecordRole(false);
        var current = await db.UpgradePaths.SingleAsync();
        current.SetSignatures(null, null);
        await db.SaveChangesAsync();
        Assert.Null(await Guard().ApproveAsync(host, name, platform, requester, null, v.CveId, Ct));
    }
}
