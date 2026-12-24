using Moq;
using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Coverage;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using static Kintsugi.Tests.Application.Coverage.CoverageTestData;

namespace Kintsugi.Tests.Application.Autonomy;

/// <summary>IP-1343: stock classes, the counts that leave retiring stock out, and the stock-ready, dead-agent and unassigned-exposed causes.
/// Made-up serials and names only; the repo is public.</summary>
public class FleetMembershipTests
{
    private static FleetMembership Of(Host host, params SnipeItAssetSnapshot[] assets) =>
        FleetMembershipRules.Of(host, SnipeMatch.Of(host.SerialNumber, SnipeMatch.Index(assets)));

    private static Host Pc() => AHost("PC-0001", "SERIAL0001");

    [Fact]
    public void CheckedOut_IsInUse_WhateverTheStatusType() =>
        Assert.Equal(FleetMembership.InUse, Of(Pc(), AnAsset(1, "SERIAL0001", "undeployable", checkedOut: true)));

    [Fact]
    public void DeployableAndNotCheckedOut_IsStockReady() =>
        Assert.Equal(FleetMembership.StockReady, Of(Pc(), AnAsset(1, "SERIAL0001", "deployable")));

    [Theory]
    [InlineData("pending")]
    [InlineData("archived")]
    [InlineData("undeployable")]
    public void PendingArchivedOrUndeployable_NotCheckedOut_IsStockRetiring(string type) =>
        Assert.Equal(FleetMembership.StockRetiring, Of(Pc(), AnAsset(1, "SERIAL0001", type)));

    [Fact]
    public void AnArchivedAsset_NotCheckedOut_IsStockRetiring() =>
        Assert.Equal(FleetMembership.StockRetiring, Of(Pc(), AnAsset(1, "SERIAL0001", "deployable", archived: true)));

    [Fact]
    public void TheLabelIsNeverRead_OnlyTheType()
    {
        var asset = SnipeItAssetSnapshot.Create(1, "SERIAL0001", "TAG-1", "Model", "Status A", "pending", false, 12, false, Now);
        Assert.Equal(FleetMembership.StockRetiring, Of(Pc(), asset));
    }

    [Fact]
    public void NotInSnipeIt_NoSnapshot_OrDuplicate_IsUnknown()
    {
        Assert.Equal(FleetMembership.Unknown, Of(Pc()));
        Assert.Equal(FleetMembership.Unknown, Of(Pc(), AnAsset(1, "SERIAL0001"), AnAsset(2, "SERIAL0001")));
    }

    [Fact]
    public void AServer_IsInUse_BecauseSnipeItDoesNotHoldServers() =>
        Assert.Equal(FleetMembership.InUse, Of(AHost("SRV-0001", "SERIAL0009", server: true), AnAsset(1, "SERIAL0009", "archived")));
}

public class FleetHygieneCauseTests
{
    private static Host Pc(string name, double? daysSinceSeen = 0, bool? osUpdate = null)
    {
        var host = new Host(name, "S-" + name, "Windows 11 Pro", operatingSystemUpdateAvailable: osUpdate);
        host.RecordHeartbeat(HostStatus.Online);
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(host, Now.AddDays(-daysSinceSeen ?? 0).AddMinutes(-1));
        return host;
    }

    private static FleetHygiene Hygiene(
        IEnumerable<(Host Host, FleetMembership Membership)> members, Dictionary<Guid, DateTimeOffset>? seen = null,
        Dictionary<Guid, HostExposure>? exposure = null, bool snipe = true) =>
        new(members.ToDictionary(m => m.Host.Id, m => m.Membership), members.Where(m => m.Membership == FleetMembership.StockRetiring).Select(m => m.Host).ToList(),
            seen ?? [], exposure ?? [], snipe);

    private static IReadOnlyList<CauseEntry> Analyze(IReadOnlyList<Host> hosts, FleetHygiene hygiene, IReadOnlyDictionary<Guid, int>? apps = null) =>
        AutonomyCauseAnalyzer.Analyze(hosts, [], apps ?? new Dictionary<Guid, int>(), Now, hygiene: hygiene);

    private static CauseEntry? Cause(IReadOnlyList<CauseEntry> c, string key) => c.FirstOrDefault(x => x.Key == key);

    // ---- stock-ready

    [Fact]
    public void StockReady_NotUpToDate_IsACauseOfItsOwn_AndOffNoCallTheUserList()
    {
        var ready = Pc("ready", daysSinceSeen: 3, osUpdate: true);
        var user = Pc("user", daysSinceSeen: 3, osUpdate: true);

        var causes = Analyze([ready, user], Hygiene([(ready, FleetMembership.StockReady), (user, FleetMembership.InUse)]));

        Assert.Equal(["ready"], Cause(causes, AutonomyCauseAnalyzer.StockReady)!.Devices.Select(d => d.Hostname));
        Assert.Equal("In stock: patch before it is issued", Cause(causes, AutonomyCauseAnalyzer.StockReady)!.Title);
        Assert.Equal(["user"], Cause(causes, AutonomyCauseAnalyzer.Disconnected)!.Devices.Select(d => d.Hostname));
    }

    [Fact]
    public void StockReady_UpToDate_IsNotListed()
    {
        var ready = Pc("ready");

        Assert.Null(Cause(Analyze([ready], Hygiene([(ready, FleetMembership.StockReady)])), AutonomyCauseAnalyzer.StockReady));
    }

    [Fact]
    public void StockReady_IsStillCountedInTheOtherCauses()
    {
        var ready = Pc("ready");
        ready.RecordRestartState(true, "update", Now.AddDays(-2));

        var causes = Analyze([ready], Hygiene([(ready, FleetMembership.StockReady)]));

        Assert.Equal(["ready"], Cause(causes, AutonomyCauseAnalyzer.Restart)!.Devices.Select(d => d.Hostname));
    }

    [Fact]
    public void AnyStock_NeverAppearsInDisconnected_ButAnUnknownHostDoes()
    {
        var retiring = Pc("retiring", 5, true);
        var unknown = Pc("unknown", 5, true);

        // Retiring stock is not among the counted hosts, as AutonomyInputs leaves it out.
        var causes = Analyze([unknown], Hygiene([(retiring, FleetMembership.StockRetiring), (unknown, FleetMembership.Unknown)]));

        Assert.Equal(["unknown"], Cause(causes, AutonomyCauseAnalyzer.Disconnected)!.Devices.Select(d => d.Hostname));
    }

    // ---- dead agent

    [Fact]
    public void DeadAgent_IsASilentAgentOfAPcCrowdStrikeSees_AndRanksAboveDisconnected()
    {
        var dead = Pc("dead", 3, true);
        var off = Pc("off", 3, true);
        var seen = new Dictionary<Guid, DateTimeOffset> { [dead.Id] = Now.AddMinutes(-30), [off.Id] = Now.AddDays(-3).AddHours(-2) };

        var causes = Analyze([dead, off], Hygiene([(dead, FleetMembership.InUse), (off, FleetMembership.InUse)], seen));

        var cause = Cause(causes, AutonomyCauseAnalyzer.DeadAgent)!;
        Assert.Equal(["dead"], cause.Devices.Select(d => d.Hostname));
        Assert.Contains("the agent isn't reaching the server", cause.Devices[0].Detail);
        Assert.StartsWith("Seen by CrowdStrike 30 minutes ago, last checked in to Kintsugi 3 days ago", cause.Devices[0].Detail);
        Assert.True(causes.ToList().IndexOf(cause) < causes.ToList().IndexOf(Cause(causes, AutonomyCauseAnalyzer.Disconnected)!));
        Assert.Equal(["off"], Cause(causes, AutonomyCauseAnalyzer.Disconnected)!.Devices.Select(d => d.Hostname));
    }

    [Theory]
    [InlineData(23.9, false)]
    [InlineData(24.0, true)]
    public void DeadAgent_NeedsCrowdStrikeAtLeast24HoursAfterTheLastCheckIn(double hoursLater, bool dead)
    {
        var checkedIn = Now.AddHours(-30);
        Assert.Equal(dead, FleetHygiene.IsDeadAgent(checkedIn, checkedIn.AddHours(hoursLater), Now));
    }

    [Fact]
    public void DeadAgent_NeedsCrowdStrikeToHaveSeenTheDeviceInTheLastDay() =>
        Assert.False(FleetHygiene.IsDeadAgent(Now.AddDays(-9), Now.AddDays(-5), Now));

    [Fact]
    public void DeadAgent_LeavesStockToTheStockRow()
    {
        var ready = Pc("ready", 3);
        var causes = Analyze([ready], Hygiene([(ready, FleetMembership.StockReady)], new() { [ready.Id] = Now.AddMinutes(-5) }));

        Assert.Null(Cause(causes, AutonomyCauseAnalyzer.DeadAgent));
    }

    // ---- unassigned and exposed

    [Theory]
    [InlineData(8, 1, 10, true)]      // a KEV finding
    [InlineData(8, 0, 1001, true)]    // more than 1,000 CVE matches
    [InlineData(8, 0, 1000, false)]   // exactly 1,000 is not more
    [InlineData(6.99, 3, 5000, false)] // under 7 days
    [InlineData(2, 3, 5000, false)]
    public void UnassignedExposed_NeedsOfflineOverSevenDays_AndAKevOrOver1000Cves(double days, int kev, int cves, bool listed)
    {
        var pc = Pc("loose", days);
        var causes = Analyze([pc], Hygiene([(pc, FleetMembership.Unknown)], exposure: new() { [pc.Id] = new HostExposure(kev, cves) }));

        Assert.Equal(listed, Cause(causes, AutonomyCauseAnalyzer.UnassignedExposed) is not null);
    }

    [Fact]
    public void UnassignedExposed_IsNeverACheckedOutPc_AndNeedsASnipeItSnapshot()
    {
        var mine = Pc("mine", 30);
        var noSnapshot = Pc("no-snapshot", 30);
        var exposure = new Dictionary<Guid, HostExposure> { [mine.Id] = new(3, 9000), [noSnapshot.Id] = new(3, 9000) };

        Assert.Null(Cause(Analyze([mine], Hygiene([(mine, FleetMembership.InUse)], exposure: exposure)), AutonomyCauseAnalyzer.UnassignedExposed));
        Assert.Null(Cause(Analyze([noSnapshot], Hygiene([(noSnapshot, FleetMembership.Unknown)], exposure: exposure, snipe: false)), AutonomyCauseAnalyzer.UnassignedExposed));
    }

    [Fact]
    public void UnassignedExposed_IsFirst_ListsRetiringStockToo_AndTheHostIsInNoOtherOfflineCause()
    {
        var loose = Pc("loose", 20, true);
        var retiring = Pc("retiring", 20, true);
        var other = Pc("other", 3, true);
        var exposure = new Dictionary<Guid, HostExposure> { [loose.Id] = new(2, 4388), [retiring.Id] = new(0, 4388) };

        var causes = Analyze([loose, other], Hygiene(
            [(loose, FleetMembership.Unknown), (retiring, FleetMembership.StockRetiring), (other, FleetMembership.InUse)], exposure: exposure));

        Assert.Equal(AutonomyCauseAnalyzer.UnassignedExposed, causes[0].Key);
        Assert.Equal(CauseCategory.Exposed, causes[0].Category);
        Assert.Equal(["loose", "retiring"], causes[0].Devices.Select(d => d.Hostname).Order());
        Assert.Equal(["other"], Cause(causes, AutonomyCauseAnalyzer.Disconnected)!.Devices.Select(d => d.Hostname));
        Assert.Contains("4,388 CVE matches", causes[0].Devices.Single(d => d.Hostname == "loose").Detail);
        Assert.Contains("2 known-exploited", causes[0].Devices.Single(d => d.Hostname == "loose").Detail);
    }

    [Fact]
    public void AnUnknownHost_IsDescribedAsAMissingOrDuplicatedSnipeItRecord_NotAsNotCheckedOut()
    {
        var pc = Pc("loose", 20);
        var causes = Analyze([pc], Hygiene([(pc, FleetMembership.Unknown)], exposure: new() { [pc.Id] = new HostExposure(1, 0) }));

        Assert.Contains("Snipe-IT record missing or duplicated", Cause(causes, AutonomyCauseAnalyzer.UnassignedExposed)!.Devices.Single().Detail);
    }

    [Fact]
    public void WithoutHygiene_NothingChanges()
    {
        var off = Pc("off", 3, true);

        var causes = AutonomyCauseAnalyzer.Analyze([off], [], new Dictionary<Guid, int>(), Now);

        Assert.Equal(["disconnected", "restart", "maintenance"], causes.Select(c => c.Key));
    }
}

public class FleetHygieneInputsTests : AutonomyFleetFixture
{
    private static Host Offline(string name, string serial)
    {
        var host = new Host(name, serial, "Windows 11 Pro", operatingSystemUpdateAvailable: true);
        host.RecordHeartbeat(HostStatus.Online);
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(host, DateTimeOffset.UtcNow.AddDays(-3));
        return host;
    }

    /// <summary>An asset the sync read just now: the reader trusts a snapshot only while it is under 26 hours old.</summary>
    private static SnipeItAssetSnapshot Fresh(int id, string serial, string type = "deployable", bool checkedOut = false, double hoursOld = 0) =>
        SnipeItAssetSnapshot.Create(id, serial, "TAG-" + id, "Model " + id, "Status " + type, type, false, 12, checkedOut, DateTimeOffset.UtcNow.AddHours(-hoursOld));

    private FleetHygieneReader Reader(params SnipeItAssetSnapshot[] assets)
    {
        var kev = new Mock<IKevExposureRepository>();
        kev.Setup(k => k.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var vulns = new Mock<IVulnerabilityRepository>();
        vulns.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulns.Setup(v => v.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulns.Setup(v => v.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return new(
            CoverageTestSupport.SnipeAssets(assets), CoverageTestSupport.Devices(), SecurityAgentTestSupport.Repository(),
            kev.Object, Paths.Object, vulns.Object, new Mock<IInstalledPackageRepository>().Object);
    }

    [Fact]
    public async Task RetiringStock_IsLeftOutOfTheHostsAndEveryFigure_AndShownAsTheStockRow()
    {
        var user = Offline("user-pc", "SERIAL0001");
        var retiring = Offline("wipe-pc", "SERIAL0002");
        var ready = Offline("ready-pc", "SERIAL0003");
        Hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { user, retiring, ready });
        var reader = Reader(
            Fresh(1, "SERIAL0001", checkedOut: true), Fresh(2, "SERIAL0002", "pending"), Fresh(3, "SERIAL0003", "deployable"));

        var inputs = await AutonomyInputs.LoadAsync(
            Hosts.Object, Failures.Object, Paths.Object, Downloads.Object, ForcedRuns.Object, Baselines.Object, CancellationToken.None, hygieneReader: reader);

        Assert.Equal(["ready-pc", "user-pc"], inputs.Hosts.Select(h => h.Hostname).Order());
        Assert.Equal(["wipe-pc"], inputs.RetiringStock.Select(h => h.Hostname));
        var causes = inputs.Causes(DateTimeOffset.UtcNow);
        Assert.Equal(["user-pc"], causes.Single(c => c.Key == AutonomyCauseAnalyzer.Disconnected).Devices.Select(d => d.Hostname));
        Assert.Equal(["ready-pc"], causes.Single(c => c.Key == AutonomyCauseAnalyzer.StockReady).Devices.Select(d => d.Hostname));
        Assert.DoesNotContain(causes.SelectMany(c => c.Devices), d => d.Hostname == "wipe-pc");
        var kpis = AutonomyKpis.Compute(inputs.Hosts, inputs.OpenFailures, inputs.AppUpdates, causes, inputs.Health, DateTimeOffset.UtcNow);
        Assert.All(kpis, k => Assert.Equal(2, k.Denominator));
    }

    [Fact]
    public async Task TheAutonomyPage_CarriesTheStockRow()
    {
        var retiring = Offline("wipe-pc", "SERIAL0002");
        Hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { retiring });
        var handler = new Kintsugi.Application.Autonomy.Queries.GetAutonomy.GetAutonomyQueryHandler(
            Hosts.Object, Events.Object, Failures.Object, Paths.Object, Downloads.Object, ForcedRuns.Object, Baselines.Object, Snapshots.Object, AiUsage.Object,
            hygieneReader: Reader(Fresh(2, "SERIAL0002", "archived")));

        var dto = await handler.Handle(new Kintsugi.Application.Autonomy.Queries.GetAutonomy.GetAutonomyQuery("30d", null), CancellationToken.None);

        Assert.Equal(0, dto.TotalHosts);
        Assert.Equal(1, dto.StockRetiring!.Count);
        Assert.Equal("wipe-pc", dto.StockRetiring.Items.Single().Hostname);
    }

    [Fact]
    public async Task ARetiringExposedPc_IsListedButChangesNeitherHeadlineFigureNorAnyShare()
    {
        var user = Offline("user-pc", "SERIAL0001");
        var retiring = Offline("wipe-pc", "SERIAL0002");
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(retiring, DateTimeOffset.UtcNow.AddDays(-30));
        Hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { user, retiring });
        var kev = new Mock<IKevExposureRepository>();
        kev.Setup(k => k.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([HostKevExposure.Create(retiring.Id, "CVE-2000-0001", DateTimeOffset.UtcNow)]);
        var vulns = new Mock<IVulnerabilityRepository>();
        vulns.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulns.Setup(v => v.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulns.Setup(v => v.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var reader = new FleetHygieneReader(
            CoverageTestSupport.SnipeAssets(Fresh(1, "SERIAL0001", checkedOut: true), Fresh(2, "SERIAL0002", "pending")),
            CoverageTestSupport.Devices(), SecurityAgentTestSupport.Repository(), kev.Object, Paths.Object,
            vulns.Object, new Mock<IInstalledPackageRepository>().Object);
        var handler = new Kintsugi.Application.Autonomy.Queries.GetAutonomy.GetAutonomyQueryHandler(
            Hosts.Object, Events.Object, Failures.Object, Paths.Object, Downloads.Object, ForcedRuns.Object, Baselines.Object, Snapshots.Object, AiUsage.Object,
            hygieneReader: reader);

        var dto = await handler.Handle(new Kintsugi.Application.Autonomy.Queries.GetAutonomy.GetAutonomyQuery("30d", null), CancellationToken.None);

        var exposed = dto.Causes.Single(c => c.Key == AutonomyCauseAnalyzer.UnassignedExposed);
        Assert.Equal(1, exposed.Devices); // still listed: wipe it or patch it
        Assert.Equal(1, dto.TotalHosts);
        Assert.Equal(1, dto.DevicesDelayed); // user-pc only
        Assert.Equal(dto.Causes.Where(c => c.Key != AutonomyCauseAnalyzer.UnassignedExposed).Sum(c => c.DeviceDays), dto.TotalDeviceDays);
        Assert.Equal(0, exposed.SharePercent);
        Assert.Equal(100, dto.Causes.Sum(c => c.SharePercent));
    }

    [Fact]
    public void TheUnreachableKpi_CountsDisconnectedDeadAgentAndUnassignedHosts_NotRetiringStock()
    {
        var now = DateTimeOffset.UtcNow;
        Host Pc(string n, int daysOff, bool update)
        {
            var h = new Host(n, "S-" + n, "Windows 11 Pro", operatingSystemUpdateAvailable: update);
            h.RecordHeartbeat(HostStatus.Online);
            typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(h, now.AddDays(-daysOff));
            return h;
        }

        var plain = Pc("plain", 3, true);
        var dead = Pc("dead", 3, true);
        var loose = Pc("loose", 20, true);
        var noUpdate = Pc("no-update", 20, false);
        var retiring = Pc("retiring", 20, true);
        var hygiene = new FleetHygiene(
            new Dictionary<Guid, FleetMembership>
            {
                [plain.Id] = FleetMembership.InUse, [dead.Id] = FleetMembership.InUse, [loose.Id] = FleetMembership.Unknown,
                [noUpdate.Id] = FleetMembership.Unknown, [retiring.Id] = FleetMembership.StockRetiring,
            },
            [retiring],
            new Dictionary<Guid, DateTimeOffset> { [dead.Id] = now.AddMinutes(-5) },
            new Dictionary<Guid, HostExposure> { [loose.Id] = new(1, 0), [noUpdate.Id] = new(1, 0), [retiring.Id] = new(1, 0) },
            true);
        var hosts = new[] { plain, dead, loose, noUpdate };
        var causes = AutonomyCauseAnalyzer.Analyze(hosts, [], new Dictionary<Guid, int>(), now, hygiene: hygiene);

        var kpis = AutonomyKpis.Compute(hosts, [], new Dictionary<Guid, int>(), causes, [], now);

        // plain (disconnected), dead (dead-agent), loose (unassigned-exposed, update waiting): three. no-update has none waiting; retiring is not counted.
        Assert.Equal(3, kpis.Single(k => k.Definition.Id == "reachability.unreachable_with_updates").Numerator);
    }

    [Fact]
    public async Task AFreshSnapshotClassifies_AStaleOneGivesUnknownEverywhere()
    {
        var user = Offline("user-pc", "SERIAL0001");
        var retiring = Offline("wipe-pc", "SERIAL0002");
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(retiring, DateTimeOffset.UtcNow.AddDays(-30));
        var hosts = new[] { user, retiring };

        var fresh = await Reader(Fresh(1, "SERIAL0001", checkedOut: true), Fresh(2, "SERIAL0002", "pending", hoursOld: 25))
            .ReadAsync(hosts, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(FleetMembership.StockRetiring, fresh.MembershipOf(retiring.Id));
        Assert.True(fresh.SnipeAvailable);

        var stale = await Reader(Fresh(1, "SERIAL0001", checkedOut: true, hoursOld: 27), Fresh(2, "SERIAL0002", "pending", hoursOld: 27))
            .ReadAsync(hosts, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(FleetMembership.Unknown, stale.MembershipOf(user.Id));
        Assert.Equal(FleetMembership.Unknown, stale.MembershipOf(retiring.Id));
        Assert.Empty(stale.RetiringHosts);
        Assert.False(stale.SnipeAvailable);
    }

    [Fact]
    public async Task AStaleSnapshot_BringsRetiringStockBackIntoTheCountedHosts_AndOffTheExposedList()
    {
        var retiring = Offline("wipe-pc", "SERIAL0002");
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(retiring, DateTimeOffset.UtcNow.AddDays(-30));
        Hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { retiring });

        var inputs = await AutonomyInputs.LoadAsync(
            Hosts.Object, Failures.Object, Paths.Object, Downloads.Object, ForcedRuns.Object, Baselines.Object, CancellationToken.None,
            hygieneReader: Reader(Fresh(2, "SERIAL0002", "pending", hoursOld: 30)));

        Assert.Equal(["wipe-pc"], inputs.Hosts.Select(h => h.Hostname));
        Assert.Empty(inputs.RetiringStock);
        Assert.DoesNotContain(inputs.Causes(DateTimeOffset.UtcNow), c => c.Key == AutonomyCauseAnalyzer.UnassignedExposed);
    }

    [Fact]
    public async Task EachCausesDeviceDays_LeaveRetiringStockOut_SoTheSlicesAddUpToTheCentre()
    {
        var user = Offline("user-pc", "SERIAL0001");
        var retiring = Offline("wipe-pc", "SERIAL0002");
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(retiring, DateTimeOffset.UtcNow.AddDays(-90));
        Hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { user, retiring });
        var kev = new Mock<IKevExposureRepository>();
        kev.Setup(k => k.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([HostKevExposure.Create(retiring.Id, "CVE-2000-0001", DateTimeOffset.UtcNow)]);
        var vulns = new Mock<IVulnerabilityRepository>();
        vulns.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulns.Setup(v => v.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulns.Setup(v => v.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var reader = new FleetHygieneReader(
            CoverageTestSupport.SnipeAssets(Fresh(1, "SERIAL0001", checkedOut: true), Fresh(2, "SERIAL0002", "pending")),
            CoverageTestSupport.Devices(), SecurityAgentTestSupport.Repository(), kev.Object, Paths.Object, vulns.Object, new Mock<IInstalledPackageRepository>().Object);
        var handler = new Kintsugi.Application.Autonomy.Queries.GetAutonomy.GetAutonomyQueryHandler(
            Hosts.Object, Events.Object, Failures.Object, Paths.Object, Downloads.Object, ForcedRuns.Object, Baselines.Object, Snapshots.Object, AiUsage.Object,
            hygieneReader: reader);

        var dto = await handler.Handle(new Kintsugi.Application.Autonomy.Queries.GetAutonomy.GetAutonomyQuery("30d", null), CancellationToken.None);

        var exposed = dto.Causes.Single(c => c.Key == AutonomyCauseAnalyzer.UnassignedExposed);
        Assert.Equal(1, exposed.Devices);   // still listed
        Assert.Equal(0, exposed.DeviceDays); // but its 90 days are not counted
        Assert.Equal(dto.TotalDeviceDays, Math.Round(dto.Causes.Where(c => c.Key != AutonomyCauseAnalyzer.ReleaseUpgrade).Sum(c => c.DeviceDays), 1));
    }
}
