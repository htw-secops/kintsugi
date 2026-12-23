using Microsoft.EntityFrameworkCore;
using Moq;
using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.Vulnerabilities.Commands.RefreshUbuntuCveStatuses;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Vulnerabilities;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Application.Vulnerabilities;

/// <summary>IP-1341: Ubuntu's verdict is fetched for the right CVEs, stored, and read back as a line per finding.</summary>
public class UbuntuVerdictTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 3, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ApplicationDbContext Context() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static Vulnerability Cve(string id, bool kev = false, double? score = null)
    {
        var v = Vulnerability.Create(id);
        if (kev) v.ApplyKevEntry(Now, Now.AddDays(14), false, null, null);
        if (score is { } s) v.ApplyDerivedScore(s, s >= 9 ? "CRITICAL" : "HIGH", "3.1", "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H");
        return v;
    }

    private static async Task Match(
        ApplicationDbContext db, string ecosystem, string package, params Vulnerability[] cves) =>
        await Match(db, ecosystem, package, installedOnALiveHost: true, cves);

    private static async Task Match(
        ApplicationDbContext db, string ecosystem, string package, bool installedOnALiveHost, params Vulnerability[] cves)
    {
        var assessment = PackageAssessment.Queue(ecosystem, package, "1.0");
        db.PackageAssessments.Add(assessment);
        if (installedOnALiveHost)
        {
            var host = new Host($"h-{package}", $"S-{package}-{Guid.NewGuid():N}", "Ubuntu", operatingSystemId: "ubuntu", operatingSystemVersionId: "22.04");
            db.Hosts.Add(host);
            db.InstalledPackages.Add(new InstalledPackage(host.Id, package, "1.0", "dpkg"));
        }
        foreach (var cve in cves)
        {
            if (db.Vulnerabilities.Local.All(v => v.CveId != cve.CveId)) db.Vulnerabilities.Add(cve);
            db.PackageVulnerabilityMatches.Add(PackageVulnerabilityMatch.Create(assessment.Id, cve.Id));
        }

        await db.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task OnlyKevAndCriticalCves_OnAnUbuntuPackage_AreChosen()
    {
        await using var db = Context();
        await Match(db, "Ubuntu:22.04", "mozjs91",
            Cve("CVE-2024-9680", kev: true), Cve("CVE-2026-0001", score: 9.8), Cve("CVE-2026-0002", score: 7.5));
        await Match(db, "Debian:12", "openssl", Cve("CVE-2026-0003", kev: true));

        var chosen = await new DistroCveStatusRepository(db).GetCvesToFetchAsync(Now.AddHours(-24), 200, Ct);

        Assert.Equal(["CVE-2024-9680", "CVE-2026-0001"], chosen.Order());
    }

    [Fact]
    public async Task ACveNoLiveHostStillHas_IsNotAskedAbout()
    {
        await using var db = Context();
        await Match(db, "Ubuntu:22.04", "gone-package", installedOnALiveHost: false, Cve("CVE-2026-0100", kev: true));
        await Match(db, "Ubuntu:22.04", "retired-host", Cve("CVE-2026-0101", kev: true));
        db.Hosts.Single(h => h.Hostname == "h-retired-host").RequestRemoval();
        await db.SaveChangesAsync(Ct);

        Assert.Empty(await new DistroCveStatusRepository(db).GetCvesToFetchAsync(Now.AddHours(-24), 200, Ct));
    }

    [Fact]
    public async Task ACveFetchedWithinADay_IsNotAskedAgain_AndTheOldestComesFirst_UpToTheCap()
    {
        await using var db = Context();
        await Match(db, "Ubuntu:22.04", "p", Cve("CVE-2026-0001", kev: true), Cve("CVE-2026-0002", kev: true),
            Cve("CVE-2026-0003", kev: true), Cve("CVE-2026-0004", kev: true));
        db.DistroCveStatuses.Add(DistroCveStatus.Create("CVE-2026-0001", "ubuntu", "jammy", "p", "ignored", null, Now.AddHours(-2)));
        db.DistroCveStatuses.Add(DistroCveStatus.Create("CVE-2026-0002", "ubuntu", "jammy", "p", "ignored", null, Now.AddDays(-3)));
        db.DistroCveStatuses.Add(DistroCveStatus.Create("CVE-2026-0003", "ubuntu", "jammy", "p", "ignored", null, Now.AddDays(-9)));
        await db.SaveChangesAsync(Ct);

        var chosen = await new DistroCveStatusRepository(db).GetCvesToFetchAsync(Now.AddHours(-24), 2, Ct);

        // 0004 was never fetched, so first; then the oldest of the stale (0003); 0001 is fresh and left alone.
        Assert.Equal(["CVE-2026-0004", "CVE-2026-0003"], chosen);
    }

    [Fact]
    public async Task Replace_SwapsTheHeldRowsForTheNewFetch_AndRemembersAnEmptyAnswer()
    {
        await using var db = Context();
        var repository = new DistroCveStatusRepository(db);
        db.DistroCveStatuses.Add(DistroCveStatus.Create("CVE-2026-0001", "ubuntu", "jammy", "p", "needed", null, Now.AddDays(-2)));
        await db.SaveChangesAsync(Ct);

        await repository.ReplaceAsync("CVE-2026-0001", "ubuntu",
            [DistroCveStatus.Create("CVE-2026-0001", "ubuntu", "jammy", "p", "released", "1.1-1", Now)], Ct);
        await db.SaveChangesAsync(Ct);
        await repository.ReplaceAsync("CVE-2026-0002", "ubuntu", [], Ct);
        await db.SaveChangesAsync(Ct);

        var held = await repository.GetAsync(["CVE-2026-0001", "CVE-2026-0002"], "ubuntu", Ct);
        var row = Assert.Single(held);
        Assert.Equal(("released", "1.1-1"), (row.Status, row.FixedVersion));
        // The empty answer is held (so it is not asked for again today) but never read back as a status.
        Assert.Equal(1, await db.DistroCveStatuses.CountAsync(s => s.CveId == "CVE-2026-0002"));
    }

    [Fact]
    public async Task TheFetch_StoresWhatUbuntuSays_AndAFailureIsAProblemLineThatChangesNothing()
    {
        var repository = new Mock<IDistroCveStatusRepository>();
        repository.Setup(r => r.GetCvesToFetchAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["CVE-2026-0001", "CVE-2026-0002"]);
        var client = new Mock<IUbuntuCveClient>();
        client.Setup(c => c.GetAsync("CVE-2026-0001", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new UbuntuCveStatus("p", "jammy", "deferred", null)]);
        client.Setup(c => c.GetAsync("CVE-2026-0002", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("503"));
        var unit = new Mock<IUnitOfWork>();

        var result = await new RefreshUbuntuCveStatusesCommandHandler(
                repository.Object, client.Object, unit.Object, new Mock<IVulnerabilityRunProgress>().Object, new FixedTime())
            .Handle(new RefreshUbuntuCveStatusesCommand(), Ct);

        Assert.Equal(1, result.Fetched);
        Assert.Contains("1 of 2", Assert.Single(result.Problems));
        repository.Verify(r => r.ReplaceAsync("CVE-2026-0001", "ubuntu", It.IsAny<IReadOnlyList<DistroCveStatus>>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(r => r.ReplaceAsync("CVE-2026-0002", It.IsAny<string>(), It.IsAny<IReadOnlyList<DistroCveStatus>>(), It.IsAny<CancellationToken>()), Times.Never);
        unit.Verify(u => u.DiscardChanges(), Times.Once);
    }

    [Fact]
    public async Task TheFetch_AsksForAtMost200CvesAPass()
    {
        var repository = new Mock<IDistroCveStatusRepository>();
        repository.Setup(r => r.GetCvesToFetchAsync(It.IsAny<DateTimeOffset>(), 200, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await new RefreshUbuntuCveStatusesCommandHandler(
                repository.Object, Mock.Of<IUbuntuCveClient>(), Mock.Of<IUnitOfWork>(), Mock.Of<IVulnerabilityRunProgress>(), new FixedTime())
            .Handle(new RefreshUbuntuCveStatusesCommand(), Ct);

        repository.Verify(r => r.GetCvesToFetchAsync(Now - TimeSpan.FromHours(24), 200, It.IsAny<CancellationToken>()), Times.Once);
    }

    // --- Reading it back ---

    private static DistroCveStatus Row(string cve, string release, string status, string package, string? fixedIn = null) =>
        DistroCveStatus.Create(cve, "ubuntu", release, package, status, fixedIn, Now);

    private static (HostVendorVerdictReader Reader, Guid Host) ReaderWith(
        string cve, string package, string ecosystem, IEnumerable<DistroCveStatus> statuses, string? archive = null)
    {
        var host = Guid.NewGuid();
        var repository = new Mock<IDistroCveStatusRepository>();
        repository.Setup(r => r.GetHostPackageFindingsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new HostPackageFinding(host, cve, ecosystem, package, "1.0", archive, true, null)]);
        repository.Setup(r => r.GetAsync(It.IsAny<IReadOnlyCollection<string>>(), "ubuntu", It.IsAny<CancellationToken>()))
            .ReturnsAsync(statuses.ToList());
        return (new HostVendorVerdictReader(repository.Object), host);
    }

    [Fact]
    public async Task ADeferredWebKit_ReadsAsNoFixFromTheVendor_NotAFailedPatch()
    {
        var (reader, host) = ReaderWith("CVE-2026-3909", "webkit2gtk", "Ubuntu:24.04",
            [Row("CVE-2026-3909", "noble", "deferred", "webkit2gtk"), Row("CVE-2026-3909", "jammy", "ignored", "webkit2gtk")]);

        var verdicts = await reader.ForHostAsync(host, "ubuntu", "24.04", [], Ct);

        var verdict = verdicts.ByCve["CVE-2026-3909"];
        Assert.Equal("Ubuntu: no fix released (deferred)", verdict.Line);
        Assert.True(verdict.NoVendorFix);
        Assert.Null(verdicts.ReleaseUpgrade);
    }

    [Fact]
    public async Task AReleasedFix_SaysWhichVersionFixedIt_AndIsNotNoFix()
    {
        var (reader, host) = ReaderWith("CVE-2026-1", "openssl", "Ubuntu:22.04", [Row("CVE-2026-1", "jammy", "released", "openssl", "3.0.2-0ubuntu1.21")]);

        var verdict = (await reader.ForHostAsync(host, "ubuntu", "22.04", [], Ct)).ByCve["CVE-2026-1"];

        Assert.Equal("Ubuntu: fixed in 3.0.2-0ubuntu1.21", verdict.Line);
        Assert.False(verdict.NoVendorFix);
    }

    [Fact]
    public async Task NotAffected_StaysListed_ButIsMarkedSoItIsNotCountedAsPatchable()
    {
        var (reader, host) = ReaderWith("CVE-2026-2", "firefox", "Ubuntu:22.04", [Row("CVE-2026-2", "jammy", "not-affected", "firefox")]);

        var verdict = (await reader.ForHostAsync(host, "ubuntu", "22.04", [], Ct)).ByCve["CVE-2026-2"];

        Assert.True(verdict.NotAffected);
        // Not affected is not "no fix available": there is nothing to fix.
        Assert.False(verdict.NoVendorFix);
        Assert.Equal("Ubuntu: not affected", verdict.Line);
    }

    [Fact]
    public async Task AnEsmOnlyFix_IsDescribedAsNeedingUbuntuPro_AndANormalFixBeatsIt()
    {
        var esm = DistroCveStatus.Create("CVE-2026-6", "ubuntu", "jammy", "libbar", "released", "2.0+esm3", Now, "esm-apps");
        var (reader, host) = ReaderWith("CVE-2026-6", "libbar", "Ubuntu:22.04", [esm]);

        var verdict = (await reader.ForHostAsync(host, "ubuntu", "22.04", [], Ct)).ByCve["CVE-2026-6"];

        Assert.Contains("through Ubuntu Pro (ESM) only", verdict.Line);
        Assert.False(verdict.NoVendorFix);
    }

    [Fact]
    public void TheEsmVariantFixture_KeepsTheSecurityRowBesideAnEsmInfraRow_AndAnEsmOnlyRowAsEsm()
    {
        var rows = UbuntuCveClient.Parse(File.ReadAllBytes(Path.Combine(
            UbuntuReleaseRoot(), "tests", "Kintsugi.Tests", "Infrastructure", "Fixtures", "ubuntu-cve-esm-variants.json")));

        var foo = rows.Single(r => r.SourcePackage == "libfoo" && r.Release == "jammy");
        Assert.Equal(("1.0-1ubuntu1.2", "security"), (foo.FixedVersion, foo.Pocket));
        var bar = rows.Single(r => r.SourcePackage == "libbar" && r.Release == "jammy");
        Assert.Equal(("2.0+esm3", "esm-apps"), (bar.FixedVersion, bar.Pocket));
        Assert.True(DistroCveStatus.IsEsmPocket(bar.Pocket));
    }

    private static string UbuntuReleaseRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Kintsugi.sln"))) directory = directory.Parent;
        return directory!.FullName;
    }

    [Fact]
    public void ASecurityRowIsKept_WhicheverOrderUbuntuListsItBesideAnEsmRow()
    {
        string Json(string first, string second) => $$"""
            {"packages":[{"name":"p","statuses":[
              {"release_codename":"jammy","status":"released","description":"{{first}}","pocket":"{{(first.Contains("esm") ? "esm-infra" : "security")}}"},
              {"release_codename":"jammy","status":"released","description":"{{second}}","pocket":"{{(second.Contains("esm") ? "esm-infra" : "security")}}"}]}]}
            """;

        foreach (var json in new[] { Json("1.0+esm1", "1.0-1"), Json("1.0-1", "1.0+esm1") })
            Assert.Equal("1.0-1", Assert.Single(UbuntuCveClient.Parse(System.Text.Encoding.UTF8.GetBytes(json))).FixedVersion);
    }

    [Fact]
    public async Task A429_StopsThePass_LeavesTheRestForTheNextOne_AndIsNotAProblem()
    {
        var repository = new Mock<IDistroCveStatusRepository>();
        repository.Setup(r => r.GetCvesToFetchAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["CVE-2026-0001", "CVE-2026-0002", "CVE-2026-0003"]);
        var client = new Mock<IUbuntuCveClient>();
        client.Setup(c => c.GetAsync("CVE-2026-0001", It.IsAny<CancellationToken>())).ReturnsAsync([new UbuntuCveStatus("p", "jammy", "ignored", null, "security")]);
        client.Setup(c => c.GetAsync("CVE-2026-0002", It.IsAny<CancellationToken>())).ThrowsAsync(new UbuntuRateLimitedException());

        var result = await new RefreshUbuntuCveStatusesCommandHandler(
                repository.Object, client.Object, Mock.Of<IUnitOfWork>(), Mock.Of<IVulnerabilityRunProgress>(), new FixedTime())
            .Handle(new RefreshUbuntuCveStatusesCommand(), Ct);

        Assert.True(result.RateLimited);
        Assert.Equal(1, result.Fetched);
        Assert.Empty(result.Problems);
        client.Verify(c => c.GetAsync("CVE-2026-0003", It.IsAny<CancellationToken>()), Times.Never);
        repository.Verify(r => r.ReplaceAsync("CVE-2026-0001", "ubuntu",
            It.Is<IReadOnlyList<DistroCveStatus>>(rows => rows.Single().Pocket == "security"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Calls_AfterTheFirstWaitAboutAQuarterOfASecond()
    {
        var repository = new Mock<IDistroCveStatusRepository>();
        repository.Setup(r => r.GetCvesToFetchAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["CVE-2026-0001", "CVE-2026-0002", "CVE-2026-0003"]);
        var client = new Mock<IUbuntuCveClient>();
        client.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var started = System.Diagnostics.Stopwatch.StartNew();
        await new RefreshUbuntuCveStatusesCommandHandler(
                repository.Object, client.Object, Mock.Of<IUnitOfWork>(), Mock.Of<IVulnerabilityRunProgress>(), new FixedTime())
            .Handle(new RefreshUbuntuCveStatusesCommand(), Ct);

        // Two pauses between three calls.
        Assert.True(started.Elapsed >= TimeSpan.FromMilliseconds(450), started.Elapsed.ToString());
    }

    [Fact]
    public async Task TheFetchChoice_UpperCasesTheCveIdBeforeComparing()
    {
        await using var db = Context();
        await Match(db, "Ubuntu:22.04", "p", Cve("CVE-2026-0200", kev: true));
        db.DistroCveStatuses.Add(DistroCveStatus.Create("CVE-2026-0200", "ubuntu", "jammy", "p", "ignored", null, Now.AddHours(-1)));
        await db.SaveChangesAsync(Ct);
        db.Vulnerabilities.Single().GetType().GetProperty("CveId")!.SetValue(db.Vulnerabilities.Single(), "cve-2026-0200");
        await db.SaveChangesAsync(Ct);

        // Held an hour ago under the upper-case id: a lower-case spelling of the same CVE is still fresh.
        Assert.Empty(await new DistroCveStatusRepository(db).GetCvesToFetchAsync(Now.AddHours(-24), 200, Ct));
    }

    [Fact]
    public async Task APackageUbuntuWillNotFixOn2204ButFixedOn2404_NeedsAReleaseUpgrade()
    {
        var (reader, host) = ReaderWith("CVE-2026-9", "foo", "Ubuntu:22.04",
            [Row("CVE-2026-9", "jammy", "ignored", "foo"), Row("CVE-2026-9", "noble", "released", "foo", "2.0-1")]);

        var upgrade = (await reader.ForHostAsync(host, "ubuntu", "22.04", [], Ct)).ReleaseUpgrade;

        Assert.NotNull(upgrade);
        Assert.Equal(("22.04", "24.04"), (upgrade.FromRelease, upgrade.ToRelease));
        Assert.Equal(
            "Release upgrade needed: Ubuntu fixed CVE-2026-9 in 24.04 but not in 22.04 (status ignored)",
            Assert.Single(upgrade.Cves).Text);
    }

    [Fact]
    public async Task AHostWhoseOwnPackageIsNotIgnoredOrDeferred_IsNotFlagged_ByAnotherPackagesStatus()
    {
        // jammy: foo ignored, bar pending; noble: foo released. The host has only bar, which Ubuntu may still fix on 22.04.
        var (reader, host) = ReaderWith("CVE-2026-8", "bar", "Ubuntu:22.04",
            [Row("CVE-2026-8", "jammy", "ignored", "foo"), Row("CVE-2026-8", "jammy", "pending", "bar"),
             Row("CVE-2026-8", "noble", "released", "foo", "2.0-1")]);

        Assert.Null((await reader.ForHostAsync(host, "ubuntu", "22.04", [], Ct)).ReleaseUpgrade);
    }

    [Fact]
    public async Task TheRealCve20249680_Mozjs91On2204_NeedsNoReleaseUpgrade_BecauseNoblesMozjsAreIgnoredToo()
    {
        // Saved real response: firefox is not-affected on jammy and noble, mozjs91 is ignored on jammy and gone on noble,
        // and GNOME's mozjs115 and mozjs102 are ignored on noble. An upgrade would fix nothing; the finding's own
        // Ubuntu status (ignored) is what says why it is still open.
        var rows = UbuntuCveClient.Parse(UbuntuReleaseTests.Fixture())
            .Select(r => DistroCveStatus.Create("CVE-2024-9680", "ubuntu", r.Release, r.SourcePackage, r.Status, r.FixedVersion, Now));
        var (reader, host) = ReaderWith("CVE-2024-9680", "mozjs91", "Ubuntu:22.04", rows);

        var verdicts = await reader.ForHostAsync(host, "ubuntu", "22.04", [], Ct);

        Assert.Null(verdicts.ReleaseUpgrade);
        Assert.Equal("Ubuntu: no fix released (ignored)", verdicts.ByCve["CVE-2024-9680"].Line);
    }

    [Fact]
    public async Task APackageUbuntuListsNoStatusForOnThisRelease_ShowsNothingRatherThanANeighboursVerdict()
    {
        var (reader, host) = ReaderWith("CVE-2026-3", "openssl", "Ubuntu:22.04", [Row("CVE-2026-3", "jammy", "ignored", "some-other-package")]);

        Assert.Empty((await reader.ForHostAsync(host, "ubuntu", "22.04", [], Ct)).ByCve);
    }

    [Theory]
    [InlineData("debian", "12")]
    [InlineData("ubuntu", "23.10")]
    [InlineData(null, null)]
    public async Task AHostWhoseReleaseIsUnknown_GetsNoVerdictAndNoQuery(string? id, string? version)
    {
        var repository = new Mock<IDistroCveStatusRepository>(MockBehavior.Strict);

        var verdicts = await new HostVendorVerdictReader(repository.Object).ForHostAsync(Guid.NewGuid(), id, version, [], Ct);

        Assert.Empty(verdicts.ByCve);
        Assert.Null(verdicts.ReleaseUpgrade);
    }

    [Fact]
    public async Task APopHost_OnlyCountsPackagesVerifiedAgainstTheUbuntuArchive()
    {
        var (reader, host) = ReaderWith("CVE-2026-4", "mozjs91", "Ubuntu:22.04",
            [Row("CVE-2026-4", "jammy", "ignored", "mozjs91"), Row("CVE-2026-4", "noble", "released", "mozjs91", "1")], archive: "focal");

        var verdicts = await reader.ForHostAsync(host, "pop", "22.04", [], Ct);

        Assert.Empty(verdicts.ByCve);
    }

    // --- The Autonomy cause ---

    [Fact]
    public void TheReleaseUpgradeCause_IsLast_ReportOnly_AndNeverPatchNowEligible()
    {
        var linux = new Host("lap", "S1", "Ubuntu 22.04", operatingSystemId: "ubuntu", operatingSystemVersionId: "22.04");
        linux.RecordHeartbeat(Kintsugi.Domain.Enums.HostStatus.Online);
        var upgrades = new Dictionary<Guid, ReleaseUpgradeDto>
        {
            [linux.Id] = new("22.04", "24.04", [new("CVE-2024-9680", "ignored", "not-affected", "t")], "s")
        };

        var causes = AutonomyCauseAnalyzer.Analyze([linux], [], new Dictionary<Guid, int>(), DateTimeOffset.UtcNow, releaseUpgrades: upgrades);

        var cause = causes[^1];
        Assert.Equal(AutonomyCauseAnalyzer.ReleaseUpgrade, cause.Key);
        Assert.Equal(CauseCategory.ReleaseUpgrade, cause.Category);
        Assert.Equal(linux.Id, Assert.Single(cause.Devices).HostId);
        Assert.False(cause.Devices.Single().PatchNowEligible);
        Assert.Equal(0, cause.PatchNowConnected + cause.PatchNowOffline);
    }

    [Fact]
    public void WithNoReleaseUpgrades_TheCauseIsAbsent()
    {
        var causes = AutonomyCauseAnalyzer.Analyze([], [], new Dictionary<Guid, int>(), DateTimeOffset.UtcNow);

        Assert.DoesNotContain(causes, c => c.Key == AutonomyCauseAnalyzer.ReleaseUpgrade);
    }
}
