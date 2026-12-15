using Moq;
using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Autonomy.Commands.RecordKevBacklogSnapshot;
using Kintsugi.Application.Autonomy.Commands.RecordKevExposures;
using Kintsugi.Application.Autonomy.Queries.GetKevBacklog;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Autonomy;

public class KevBacklogTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    /// <summary>An exploited CVE that CISA added this many days ago; null for one with no added date.</summary>
    private static KevListing Kev(string id, int? addedDaysAgo) => new(id, addedDaysAgo is { } d ? Now.AddDays(-d) : null);

    private static Host SeenHost(string name, DateTimeOffset lastSeen)
    {
        var host = new Host(name, "S-" + name, "Windows 11 Pro");
        host.RecordHeartbeat(HostStatus.Online);
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(host, lastSeen);
        return host;
    }

    [Fact]
    public void ADeviceIsOverdueWhenAnOpenExploitedCveIsOlderThanTheTarget_AndCountedOnce()
    {
        var late = SeenHost("late", Now.AddHours(-1));
        var both = SeenHost("both", Now.AddHours(-1));
        var fine = SeenHost("fine", Now.AddHours(-1));
        var clean = SeenHost("clean", Now.AddHours(-1));
        var exploited = new[] { Kev("CVE-1", 17), Kev("CVE-2", 24), Kev("CVE-3", 3) };
        var unpatched = new Dictionary<Guid, HashSet<string>>
        {
            [late.Id] = ["CVE-1"],
            [both.Id] = ["CVE-1", "CVE-2", "CVE-NOT-EXPLOITED"],   // two overdue CVEs, still one device
            [fine.Id] = ["CVE-3"],
        };

        var p = KevBacklog.Compute([late, both, fine, clean], unpatched, exploited, Now);

        Assert.Equal(3, p.DevicesOpen);        // clean has none; a CVE not on the list does not count
        Assert.Equal(2, p.Overdue);
        Assert.Equal(1, p.WithinTarget);
        Assert.Equal(p.DevicesOpen, p.WithinTarget + p.Overdue);
        Assert.Equal("CVE-1", p.TopCveId);     // on two devices
        Assert.Equal(2, p.TopCveDevices);
    }

    [Fact]
    public void TheFourteenthDayIsStillWithinTarget_TheFifteenthIsOverdue()
    {
        var host = SeenHost("pc", Now);
        var unpatched = new Dictionary<Guid, HashSet<string>> { [host.Id] = ["CVE-1"] };

        var dueToday = KevBacklog.Compute([host], unpatched, [Kev("CVE-1", 14)], Now);
        var dueYesterday = KevBacklog.Compute([host], unpatched, [Kev("CVE-1", 15)], Now);

        Assert.Equal(0, dueToday.Overdue);
        Assert.Equal(1, dueYesterday.Overdue);
    }

    [Fact]
    public void WithinTargetAndDueInTheNextSevenDaysAreCountedApart()
    {
        var soon = SeenHost("soon", Now);
        var later = SeenHost("later", Now);
        var exploited = new[] { Kev("CVE-S", 7), Kev("CVE-L", 6) };
        var unpatched = new Dictionary<Guid, HashSet<string>> { [soon.Id] = ["CVE-S"], [later.Id] = ["CVE-L"] };

        var p = KevBacklog.Compute([soon, later], unpatched, exploited, Now);

        Assert.Equal(2, p.WithinTarget);
        Assert.Equal(1, p.DueWithin7Days);
    }

    [Fact]
    public void OverdueDevicesNotSeenForSevenDaysAreCountedApart()
    {
        var off = SeenHost("off", Now.AddDays(-7));
        var on = SeenHost("on", Now.AddDays(-6));
        var exploited = new[] { Kev("CVE-1", 19) };
        var unpatched = new Dictionary<Guid, HashSet<string>> { [off.Id] = ["CVE-1"], [on.Id] = ["CVE-1"] };

        var p = KevBacklog.Compute([off, on], unpatched, exploited, Now);

        Assert.Equal(2, p.Overdue);
        Assert.Equal(1, p.OverdueNotSeen7Days);
    }

    [Fact]
    public void ACveWithNoAddedDateNeverMakesADeviceOverdue_AndNoFleetGivesZeroes()
    {
        var host = SeenHost("pc", Now);
        var unpatched = new Dictionary<Guid, HashSet<string>> { [host.Id] = ["CVE-1"] };

        var p = KevBacklog.Compute([host], unpatched, [Kev("CVE-1", null)], Now);

        Assert.Equal((1, 0, 1), (p.DevicesOpen, p.Overdue, p.WithinTarget));
        Assert.Equal(new KevBacklogPoint(0, 0, 0, 0, 0, null, 0), KevBacklog.Compute([], new Dictionary<Guid, HashSet<string>>(), [], Now));
    }

    /// <summary>The CrowdStrike page's clock: 14 days from when Falcon found the CVE on that device, whatever CISA's date.</summary>
    [Fact]
    public void FalconsFoundDateSetsTheClockForThatDevice_OtherDevicesFallBackToCisasDate()
    {
        var found = SeenHost("found", Now);
        var foundLongAgo = SeenHost("old", Now);
        var notInFalcon = SeenHost("cisa", Now);
        var unpatched = new Dictionary<Guid, HashSet<string>>
        {
            [found.Id] = ["CVE-1"],
            [foundLongAgo.Id] = ["CVE-2"],
            [notInFalcon.Id] = ["CVE-1"],
        };
        // CVE-1 has been on CISA's list for 30 days but Falcon found it on "found" 8 days ago; CVE-2 is new to CISA (2 days)
        // but Falcon has seen it on "old" for 20.
        var falcon = KevBacklog.FoundDates(new[]
        {
            Finding(found.Id, "cve-1", Now.AddDays(-8)),
            Finding(foundLongAgo.Id, "CVE-2", Now.AddDays(-20)),
            Finding(foundLongAgo.Id, "CVE-2", Now.AddDays(-3)),          // a second row: the earliest counts
            Finding(notInFalcon.Id, "CVE-1", Now.AddDays(-1), KevFindingState.StaleDuplicate),   // not an open finding
        });

        var p = KevBacklog.Compute([found, foundLongAgo, notInFalcon], unpatched, [Kev("CVE-1", 30), Kev("CVE-2", 2)], Now, falcon);

        Assert.Equal((3, 2, 1), (p.DevicesOpen, p.Overdue, p.WithinTarget));   // "old" by Falcon's date, "cisa" by CISA's
        Assert.Equal(1, p.DueWithin7Days);   // "found" is due in 6 days by Falcon's date, not long overdue by CISA's
    }

    [Fact]
    public void TheFourteenthDayFromFalconsFoundDateIsStillWithinTarget_TheFifteenthIsOverdue()
    {
        var host = SeenHost("pc", Now);
        var unpatched = new Dictionary<Guid, HashSet<string>> { [host.Id] = ["CVE-1"] };

        var dueToday = KevBacklog.Compute([host], unpatched, [Kev("CVE-1", null)], Now, KevBacklog.FoundDates([Finding(host.Id, "CVE-1", Now.AddDays(-14))]));
        var dueYesterday = KevBacklog.Compute([host], unpatched, [Kev("CVE-1", null)], Now, KevBacklog.FoundDates([Finding(host.Id, "CVE-1", Now.AddDays(-15))]));

        Assert.Equal(0, dueToday.Overdue);
        Assert.Equal(1, dueYesterday.Overdue);
    }

    [Fact]
    public async Task TheHandlersReadFalconsFoundDates()
    {
        var host = SeenHost("pc", DateTimeOffset.UtcNow);
        var (hosts, upgradePaths, vulnerabilities, packages) = Sources(host);   // CISA added CVE-1 20 days ago: overdue by CISA
        var falcon = new Mock<IKevFindingRepository>();
        falcon.Setup(r => r.GetAllReadOnlyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Finding(host.Id, "CVE-1", DateTimeOffset.UtcNow.AddDays(-2)) });
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        snapshots.Setup(r => r.GetSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<KevBacklogSnapshot>());

        var result = await new GetKevBacklogQueryHandler(hosts.Object, upgradePaths.Object, vulnerabilities.Object, packages.Object, snapshots.Object, falcon.Object, NoOwn())
            .Handle(new GetKevBacklogQuery(), CancellationToken.None);

        Assert.Equal((1, 0, 1), (result.Today.DevicesOpen, result.Today.Overdue, result.Today.WithinTarget));
    }

    [Fact]
    public async Task WithoutFalconTheClockRunsFromKintsugisFirstSeenDate_NotCisasAddedDate()
    {
        var host = SeenHost("pc", DateTimeOffset.UtcNow);
        var (hosts, upgradePaths, vulnerabilities, packages) = Sources(host);   // CISA added CVE-1 20 days ago: overdue by CISA
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        snapshots.Setup(r => r.GetSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<KevBacklogSnapshot>());
        var seenYesterday = HostKevExposure.Create(host.Id, "cve-1", DateTimeOffset.UtcNow.AddDays(-1));

        var result = await new GetKevBacklogQueryHandler(hosts.Object, upgradePaths.Object, vulnerabilities.Object, packages.Object, snapshots.Object, NoFalcon(), NoOwn(seenYesterday))
            .Handle(new GetKevBacklogQuery(), CancellationToken.None);

        Assert.Equal((1, 0, 1), (result.Today.DevicesOpen, result.Today.Overdue, result.Today.WithinTarget));
    }

    [Fact]
    public async Task FalconsFoundDateStillWinsOverKintsugisFirstSeenDate()
    {
        var host = SeenHost("pc", DateTimeOffset.UtcNow);
        var (hosts, upgradePaths, vulnerabilities, packages) = Sources(host);
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        snapshots.Setup(r => r.GetSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<KevBacklogSnapshot>());
        var falcon = new Mock<IKevFindingRepository>();
        falcon.Setup(r => r.GetAllReadOnlyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Finding(host.Id, "CVE-1", DateTimeOffset.UtcNow.AddDays(-30)) });
        var seenYesterday = HostKevExposure.Create(host.Id, "CVE-1", DateTimeOffset.UtcNow.AddDays(-1));

        var result = await new GetKevBacklogQueryHandler(hosts.Object, upgradePaths.Object, vulnerabilities.Object, packages.Object, snapshots.Object, falcon.Object, NoOwn(seenYesterday))
            .Handle(new GetKevBacklogQuery(), CancellationToken.None);

        Assert.Equal((1, 1), (result.Today.DevicesOpen, result.Today.Overdue));
    }

    [Fact]
    public async Task ARecordedDayKeepsItsCounts_AndIsNotRecordedTwiceInADay()
    {
        var host = SeenHost("pc", DateTimeOffset.UtcNow);
        var (hosts, upgradePaths, vulnerabilities, packages) = Sources(host);
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        KevBacklogSnapshot? written = null;
        snapshots.Setup(r => r.AddAsync(It.IsAny<KevBacklogSnapshot>(), It.IsAny<CancellationToken>())).Callback<KevBacklogSnapshot, CancellationToken>((s, _) => written = s).Returns(Task.CompletedTask);
        snapshots.SetupSequence(r => r.ExistsForDateAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(false).ReturnsAsync(true);
        var handler = new RecordKevBacklogSnapshotCommandHandler(hosts.Object, upgradePaths.Object, vulnerabilities.Object, packages.Object, snapshots.Object, new Mock<IUnitOfWork>().Object, NoFalcon(), NoOwn());

        Assert.True(await handler.Handle(new RecordKevBacklogSnapshotCommand(), CancellationToken.None));
        Assert.False(await handler.Handle(new RecordKevBacklogSnapshotCommand(), CancellationToken.None));

        Assert.Equal((1, 1, 0, "CVE-1"), (written!.DevicesOpen, written.DevicesOverdue, written.DevicesWithinTarget, written.TopCveId));
        snapshots.Verify(r => r.AddAsync(It.IsAny<KevBacklogSnapshot>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TheQueryReturnsRecordedDaysBeforeTodayAndTodayLive_NothingMadeUp()
    {
        var host = SeenHost("pc", DateTimeOffset.UtcNow);
        var (hosts, upgradePaths, vulnerabilities, packages) = Sources(host);
        var today = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero);
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        snapshots.Setup(r => r.GetSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            KevBacklogSnapshot.Record(today.AddDays(-1), 5, 3, 2, 1, 1, "CVE-1", 4),
            KevBacklogSnapshot.Record(today, 9, 9, 0, 0, 0, null, 0),   // today's stored row is replaced by the live point
        });
        var handler = new GetKevBacklogQueryHandler(hosts.Object, upgradePaths.Object, vulnerabilities.Object, packages.Object, snapshots.Object, NoFalcon(), NoOwn());

        var result = await handler.Handle(new GetKevBacklogQuery(), CancellationToken.None);

        Assert.Single(result.Series);
        Assert.Equal(today.AddDays(-1), result.Series[0].DateUtc);
        Assert.Equal(1, result.Today.DevicesOpen);
        Assert.Equal(today, result.Today.DateUtc);
        Assert.Contains("CrowdStrike found it", result.Target);
        Assert.Contains("CISA", result.Target);
    }

    [Fact]
    public async Task ADeviceWhoseAppKintsugiThinksIsCurrentIsStillOpen_ThePatchedSideCounts()
    {
        var host = SeenHost("pc", DateTimeOffset.UtcNow);
        var (hosts, upgradePaths, vulnerabilities, packages) = Sources(host);
        // The upgrade path says Chrome is current (UpdateAvailable == false), yet the installed version has the CVE.
        upgradePaths.Setup(r => r.GetInstallationPatchStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new InstallationPatchStatus(host.Id, "Chrome", "1.0", false),
        });

        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        snapshots.Setup(r => r.GetSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<KevBacklogSnapshot>());
        var handler = new GetKevBacklogQueryHandler(hosts.Object, upgradePaths.Object, vulnerabilities.Object, packages.Object, snapshots.Object, NoFalcon(), NoOwn());

        var result = await handler.Handle(new GetKevBacklogQuery(), CancellationToken.None);

        Assert.Equal((1, 1, "CVE-1"), (result.Today.DevicesOpen, result.Today.Overdue, result.Today.TopCveId));
    }

    [Fact]
    public async Task NoHostsMeansNoRowIsRecorded()
    {
        var (hosts, upgradePaths, vulnerabilities, packages) = Sources(SeenHost("pc", DateTimeOffset.UtcNow));
        hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Host>());
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        snapshots.Setup(r => r.ExistsForDateAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var handler = new RecordKevBacklogSnapshotCommandHandler(hosts.Object, upgradePaths.Object, vulnerabilities.Object, packages.Object, snapshots.Object, new Mock<IUnitOfWork>().Object, NoFalcon(), NoOwn());

        Assert.False(await handler.Handle(new RecordKevBacklogSnapshotCommand(), CancellationToken.None));

        snapshots.Verify(r => r.AddAsync(It.IsAny<KevBacklogSnapshot>(), It.IsAny<CancellationToken>()), Times.Never);
        vulnerabilities.Verify(r => r.GetKnownExploitedApplicationCveMatchesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>An in-memory exposure store: the handler's adds and removes land here, as the database would hold them.</summary>
    private static (Mock<IKevExposureRepository>, List<HostKevExposure>) ExposureStore()
    {
        var store = new List<HostKevExposure>();
        var repo = new Mock<IKevExposureRepository>();
        repo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => store.ToList());
        repo.Setup(r => r.AddAsync(It.IsAny<HostKevExposure>(), It.IsAny<CancellationToken>())).Callback<HostKevExposure, CancellationToken>((e, _) => store.Add(e)).Returns(Task.CompletedTask);
        repo.Setup(r => r.Remove(It.IsAny<HostKevExposure>())).Callback<HostKevExposure>(e => store.Remove(e));
        return (repo, store);
    }

    [Fact]
    public async Task AnExposureKeepsTheDayItWasFirstSeen_AndGoesWhenTheCveCloses()
    {
        var host = SeenHost("pc", DateTimeOffset.UtcNow);
        var (hosts, upgradePaths, vulnerabilities, packages) = Sources(host);
        var (exposures, store) = ExposureStore();
        var clock = new Clock(new DateTimeOffset(2026, 12, 1, 6, 0, 0, TimeSpan.Zero));
        var handler = new RecordKevExposuresCommandHandler(hosts.Object, upgradePaths.Object, vulnerabilities.Object, packages.Object, exposures.Object, new Mock<IUnitOfWork>().Object, clock);

        Assert.True(await handler.Handle(new RecordKevExposuresCommand(), CancellationToken.None));
        clock.Now = clock.Now.AddDays(5);
        await handler.Handle(new RecordKevExposuresCommand(), CancellationToken.None);

        var row = Assert.Single(store);
        Assert.Equal((host.Id, "CVE-1"), (row.HostId, row.Cve));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 6, 0, 0, TimeSpan.Zero), row.FirstSeenUtc);   // not restarted by the second run
        Assert.Equal(clock.Now, row.LastSeenUtc);

        vulnerabilities.Setup(r => r.GetKnownExploitedApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ApplicationCveMatch>());
        await handler.Handle(new RecordKevExposuresCommand(), CancellationToken.None);

        Assert.Empty(store);
    }

    [Fact]
    public async Task NoHostsMeansTheExposureHistoryIsLeftAlone()
    {
        var (hosts, upgradePaths, vulnerabilities, packages) = Sources(SeenHost("pc", DateTimeOffset.UtcNow));
        hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Host>());
        var (exposures, _) = ExposureStore();
        var handler = new RecordKevExposuresCommandHandler(hosts.Object, upgradePaths.Object, vulnerabilities.Object, packages.Object, exposures.Object, new Mock<IUnitOfWork>().Object, TimeProvider.System);

        Assert.False(await handler.Handle(new RecordKevExposuresCommand(), CancellationToken.None));

        exposures.Verify(r => r.Remove(It.IsAny<HostKevExposure>()), Times.Never);
    }

    private static HostKevFinding Finding(Guid hostId, string cve, DateTimeOffset found, KevFindingState state = KevFindingState.Open)
    {
        var finding = HostKevFinding.Create("falcon", Guid.NewGuid().ToString(), found);
        finding.Refresh(hostId, state, cve, null, null, null, null, found, foundUtc: found);
        return finding;
    }

    private static IKevExposureRepository NoOwn(params HostKevExposure[] rows)
    {
        var own = new Mock<IKevExposureRepository>();
        own.Setup(r => r.GetAllReadOnlyAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rows);
        return own.Object;
    }

    /// <summary>Falcon not configured: no rows, so every device runs on CISA's date.</summary>
    private static IKevFindingRepository NoFalcon()
    {
        var falcon = new Mock<IKevFindingRepository>();
        falcon.Setup(r => r.GetAllReadOnlyAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<HostKevFinding>());
        return falcon.Object;
    }

    /// <summary>One host with one overdue exploited CVE, through the real per-host exposure logic.</summary>
    private static (Mock<IHostRepository>, Mock<IUpgradePathRepository>, Mock<IVulnerabilityRepository>, Mock<IInstalledPackageRepository>) Sources(Host host)
    {
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { host });
        var upgradePaths = new Mock<IUpgradePathRepository>();
        upgradePaths.Setup(r => r.GetInstallationPatchStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new InstallationPatchStatus(host.Id, "Chrome", "1.0", true),
        });
        var vulnerabilities = new Mock<IVulnerabilityRepository>();
        vulnerabilities.Setup(r => r.GetKnownExploitedApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { new ApplicationCveMatch("chrome", "1.0", "CVE-1") });
        vulnerabilities.Setup(r => r.GetKnownExploitedOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<OperatingSystemCveMatch>());
        vulnerabilities.Setup(r => r.GetKnownExploitedPackageCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<PackageCveMatch>());
        vulnerabilities.Setup(r => r.GetKevListingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Kev("CVE-1", 20) });
        return (hosts, upgradePaths, vulnerabilities, new Mock<IInstalledPackageRepository>());
    }
}
