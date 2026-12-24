using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Coverage;
using Kintsugi.Application.SnipeIt;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using static Kintsugi.Tests.Application.Coverage.CoverageTestData;

namespace Kintsugi.Tests.Application.Coverage;

/// <summary>The five numbers behind the Autonomy page's Coverage panel (IP-1320). Every value is made up.</summary>
public class GetCoverageQueryTests
{
    private readonly SettableTime _time = new(Now);
    private readonly List<Host> _hosts = [];
    private readonly List<FalconDevice> _devices = [];
    private readonly List<SnipeItAssetSnapshot> _assets = [];
    private readonly List<HostSecurityAgent> _agents = [];
    private FalconSettings? _falcon = Pulled();

    private static FalconSettings Pulled()
    {
        var settings = FalconSettings.Create(true, "client-id", "client-secret-made-up", "https://api.crowdstrike.com", null);
        settings.RecordDevicePull(1, Now);
        return settings;
    }

    private static SnipeItSettings SnipeSettings() => SnipeItSettings.Create(
        new SnipeItSettingsValues("https://snipe.example.com", "snipe-token", true, true, 12, 13, 17, 3, new Dictionary<string, string>(), null),
        SnipeItFacts.Keys);

    private Task<CoverageDto> Run()
    {
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_hosts);
        return new GetCoverageQueryHandler(
                hosts.Object, SecurityAgentTestSupport.Repository(_agents), SecurityAgentTestSupport.Expecting("crowdstrike_falcon"),
                CoverageTestSupport.Devices(_devices.ToArray()), CoverageTestSupport.FalconSettings(_falcon),
                CoverageTestSupport.SnipeAssets(_assets.ToArray()), CoverageTestSupport.SnipeSettings(SnipeSettings()), _time)
            .Handle(new GetCoverageQuery(), CancellationToken.None);
    }

    [Fact]
    public async Task InCrowdStrikeNotKintsugi_CountsRecentComputers_ServersIncluded_PhonesAndMatchedLeftOut_AtThe14DayEdge()
    {
        var known = AHost("PC-0001", "SERIAL0001");
        _hosts.Add(known);
        _devices.AddRange(
        [
            ADevice("aid-known", "PC-0001", "SERIAL0001", Now.AddDays(-1)),
            ADevice("aid-edge", "ghost-1", "GHOST0001", Now.AddDays(-14)),
            ADevice("aid-late", "ghost-2", "GHOST0002", Now.AddDays(-14).AddSeconds(-1)),
            ADevice("aid-server", "ghost-3", "GHOST0003", Now.AddDays(-2), productType: "Server"),
            ADevice("aid-dc", "ghost-4", "GHOST0004", Now.AddDays(-2), productType: "Domain Controller"),
            ADevice("aid-phone", "ghost-5", "GHOST0005", Now.AddDays(-2), platform: "Windows", productType: "Mobile"),
            ADevice("aid-ios", "ghost-6", "GHOST0006", Now.AddDays(-2), platform: "iOS", productType: "Workstation"),
            ADevice("aid-android", "ghost-7", "GHOST0007", Now.AddDays(-2), platform: "Android", productType: "Workstation"),
        ]);

        var coverage = await Run();

        Assert.Equal(["ghost-1", "ghost-3", "ghost-4"], coverage.InCrowdStrikeNotKintsugi.Items.Select(d => d.Hostname));
        Assert.Equal(3, coverage.InCrowdStrikeNotKintsugi.Count);
        Assert.False(coverage.InCrowdStrikeNotKintsugi.Truncated);
        Assert.True(coverage.CrowdStrikeAvailable);
    }

    [Fact]
    public async Task OnlineInCrowdStrikeSilentInKintsugi_IsAHostCrowdStrikeSawADayOrMoreAfterItLastCheckedIn()
    {
        var dead = AHost("PC-0001", "SERIAL0001");
        var fine = AHost("PC-0002", "SERIAL0002");
        var offBoth = AHost("PC-0003", "SERIAL0003");
        var edge = AHost("PC-0004", "SERIAL0004");
        _hosts.AddRange([dead, fine, offBoth, edge]);
        void Seen(Host h, DateTimeOffset at) => typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(h, at);
        Seen(dead, Now.AddDays(-3)); Seen(fine, Now.AddMinutes(-5)); Seen(offBoth, Now.AddDays(-9)); Seen(edge, Now.AddHours(-24));
        _devices.AddRange(
        [
            ADevice("aid-1", "PC-0001", "SERIAL0001", Now.AddMinutes(-20)),
            ADevice("aid-2", "PC-0002", "SERIAL0002", Now.AddMinutes(-20)),
            ADevice("aid-3", "PC-0003", "SERIAL0003", Now.AddDays(-8)),
            ADevice("aid-4", "PC-0004", "SERIAL0004", Now.AddMinutes(-30)),
        ]);

        var coverage = await Run();

        Assert.Equal(["PC-0001"], coverage.OnlineInCrowdStrikeSilentInKintsugi!.Items.Select(h => h.Hostname));
        Assert.Equal("deadAgent", coverage.OnlineInCrowdStrikeSilentInKintsugi.Items[0].Word);
        Assert.Contains("the agent isn't reaching the server", coverage.OnlineInCrowdStrikeSilentInKintsugi.Items[0].Reason);
    }

    [Fact]
    public async Task InKintsugiNotCrowdStrike_IsTheHostsWhoseWordIsNotInCrowdStrikeOrNotSeen()
    {
        var missing = AHost("PC-0001", "SERIAL0001");
        var stale = AHost("PC-0002", "SERIAL0002");
        var fine = AHost("PC-0003", "SERIAL0003");
        _hosts.AddRange([missing, stale, fine]);
        // Host.RecordHeartbeat stamps the real clock, so CrowdStrike's last seen is set from each host's own check-in
        // and the test clock stays at Now (the pull's time). Moving the test clock to the real time instead made this
        // fail once the real date was more than 26 hours past Now: the CrowdStrike view read as stale.
        _devices.Add(ADevice("aid-2", "PC-0002", "SERIAL0002", stale.LastSeenUtc!.Value.AddDays(-30)));
        _devices.Add(ADevice("aid-3", "PC-0003", "SERIAL0003", fine.LastSeenUtc!.Value));
        _agents.AddRange([Falcon(missing.Id, "x1"), Falcon(stale.Id, "aid-2"), Falcon(fine.Id, "aid-3")]);

        var coverage = await Run();

        Assert.Equal(["PC-0001", "PC-0002"], coverage.InKintsugiNotCrowdStrike.Items.Select(h => h.Hostname));
        Assert.Equal([CrowdStrikeStatus.NotInCrowdStrike, CrowdStrikeStatus.NotSeen], coverage.InKintsugiNotCrowdStrike.Items.Select(h => h.Word));
    }

    [Fact]
    public async Task NotInSnipe_IsEndUserDevicesOnly_WithAnUnmatchableSerialShownWithItsReason()
    {
        _hosts.AddRange(
        [
            AHost("PC-0001", "SERIAL0001"),
            AHost("PC-0002", "SERIAL0002"),
            AHost("PC-0003", "None"),
            AHost("SRV-0001", "SERIAL0004", server: true),
        ]);
        _assets.Add(AnAsset(1, "SERIAL0001"));

        var coverage = await Run();

        Assert.Equal(["PC-0002", "PC-0003"], coverage.NotInSnipe.Items.Select(h => h.Hostname));
        Assert.Contains("can't be matched", coverage.NotInSnipe.Items[1].Reason);
        Assert.DoesNotContain("SRV-0001", coverage.NotInSnipe.Items.Select(h => h.Hostname));
    }

    [Fact]
    public async Task RetiredButOnline_NeedsANonDeployableOrArchivedAsset_AndACheckInWithin7DaysInclusive()
    {
        var retired = AHost("PC-0001", "SERIAL0001");
        var archived = AHost("PC-0002", "SERIAL0002");
        var live = AHost("PC-0003", "SERIAL0003");
        _hosts.AddRange([retired, archived, live]);
        _assets.AddRange([AnAsset(1, "SERIAL0001", "undeployable"), AnAsset(2, "SERIAL0002", "archived", archived: true), AnAsset(3, "SERIAL0003")]);

        _time.Now = retired.LastSeenUtc!.Value.AddDays(7);
        var edge = await Run();
        Assert.Equal(["PC-0001", "PC-0002"], edge.RetiredButOnline.Items.Select(h => h.Hostname));
        Assert.Equal("https://snipe.example.com/hardware/1", edge.RetiredButOnline.Items[0].Link);
        Assert.Equal("TAG-1", edge.RetiredButOnline.Items[0].AssetTag);

        _time.Now = retired.LastSeenUtc!.Value.AddDays(7).AddMinutes(1);
        Assert.Equal(0, (await Run()).RetiredButOnline.Count);
    }

    [Fact]
    public async Task DeployedNotInKintsugi_NeedsALiveCheckedOutDeployablePcCategoryAsset_WithNoHostOfThatSerial()
    {
        _hosts.Add(AHost("PC-0001", "SERIAL0001"));
        _assets.AddRange(
        [
            AnAsset(1, "SERIAL0001", checkedOut: true),                       // has a host: left out
            AnAsset(2, "GHOST0002", checkedOut: true),                        // laptop
            AnAsset(3, "GHOST0003", checkedOut: true, category: 13),          // desktop
            AnAsset(4, "GHOST0004", checkedOut: true, category: 17),          // tablet
            AnAsset(5, "GHOST0005", checkedOut: true, category: 99),          // a monitor, say: not a PC category
            AnAsset(6, "GHOST0006", checkedOut: false),                       // not checked out
            AnAsset(7, "GHOST0007", "undeployable", checkedOut: true),        // not deployable
            AnAsset(8, "GHOST0008", "archived", archived: true, checkedOut: true),
            AnAsset(9, "GHOST0009", checkedOut: true, category: null),
        ]);

        var coverage = await Run();

        Assert.Equal(["TAG-2", "TAG-3", "TAG-4"], coverage.DeployedNotInKintsugi.Items.Select(a => a.AssetTag));
        Assert.Equal("https://snipe.example.com/hardware/2", coverage.DeployedNotInKintsugi.Items[0].Link);
    }

    [Fact]
    public async Task DeployedNotInKintsugi_StillCountsAnAssetWithNoUsableSerial_AndSaysWhy()
    {
        _assets.AddRange(
        [
            AnAsset(1, "GHOST0001", checkedOut: true),
            AnAsset(2, null, checkedOut: true),
            AnAsset(3, "None", checkedOut: true),
        ]);

        var items = (await Run()).DeployedNotInKintsugi.Items;

        Assert.Equal(3, items.Count);
        Assert.Null(items.Single(a => a.AssetTag == "TAG-1").Reason);
        Assert.All(items.Where(a => a.AssetTag != "TAG-1"), a => Assert.Equal("Serial missing or a placeholder in Snipe-IT", a.Reason));
    }

    [Fact]
    public async Task AListIsCappedAtAThousand_WithTheRealCountAndTruncated()
    {
        _devices.AddRange(Enumerable.Range(1, 1001).Select(i => ADevice("aid" + i, $"ghost-{i:0000}", "GHOST" + i, Now)));

        var coverage = await Run();

        Assert.Equal(1001, coverage.InCrowdStrikeNotKintsugi.Count);
        Assert.Equal(1000, coverage.InCrowdStrikeNotKintsugi.Items.Count);
        Assert.True(coverage.InCrowdStrikeNotKintsugi.Truncated);
    }

    [Fact]
    public async Task WithoutTheCloudViewOrASnipeSnapshot_ThoseListsAreEmpty_AndTheDatesSayWhy()
    {
        _hosts.Add(AHost("PC-0001", "SERIAL0001"));
        _devices.Add(ADevice("aid", "ghost-1", "GHOST0001", Now));
        _falcon = null;

        var coverage = await Run();

        Assert.False(coverage.CrowdStrikeAvailable);
        Assert.Null(coverage.CrowdStrikePulledUtc);
        Assert.Null(coverage.SnipePulledUtc);
        Assert.Equal(0, coverage.InCrowdStrikeNotKintsugi.Count);
        Assert.Equal(0, coverage.InKintsugiNotCrowdStrike.Count);
        Assert.Equal(0, coverage.NotInSnipe.Count);

        // A pull older than 26 hours is just as unavailable.
        _falcon = Pulled();
        _time.Now = Now.AddHours(27);
        Assert.False((await Run()).CrowdStrikeAvailable);
    }
}
