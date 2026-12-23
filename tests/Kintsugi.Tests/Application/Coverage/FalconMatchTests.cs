using Kintsugi.Application.Coverage;
using Kintsugi.Domain.Entities;
using static Kintsugi.Tests.Application.Coverage.CoverageTestData;

namespace Kintsugi.Tests.Application.Coverage;

public class FalconMatchTests
{
    private static FalconMatch Build(
        IReadOnlyList<Host> hosts, IReadOnlyList<FalconDevice> devices, IEnumerable<HostSecurityAgent>? agents = null,
        IEnumerable<HostSecurityAgentDeviceId>? history = null) =>
        FalconMatch.Build(hosts, agents ?? [], history ?? [], devices);

    [Fact]
    public void ADevice_MatchesTheHostWhoseAidHistoryHoldsItsId_CurrentOrOld()
    {
        var current = AHost("PC-0001", "SERIAL0001");
        var old = AHost("PC-0002", "SERIAL0002");
        var match = Build(
            [current, old], [ADevice("aid-new"), ADevice("aid-old")],
            agents: [Falcon(current.Id, "aid-new")], history: [History(old.Id, "aid-old")]);

        Assert.Same(current, match.HostFor(ADevice("aid-new")));
        Assert.Same(old, match.HostFor(ADevice("aid-old")));
        Assert.Null(match.HostFor(ADevice("aid-unknown")));
    }

    [Fact]
    public void ADevice_FallsBackToTheSerial_ThenToTheHostnameBeforeItsFirstDot()
    {
        var bySerial = AHost("PC-0001", "SERIAL0001");
        var byName = AHost("PC-0002", "SERIAL0002");
        var match = Build([bySerial, byName], []);

        Assert.Same(bySerial, match.HostFor(ADevice("a", "other-name", " serial0001 ")));
        Assert.Same(byName, match.HostFor(ADevice("b", "pc-0002.corp.example.com", "OTHERSERIAL")));
    }

    [Fact]
    public void AHostnameHeldByTwoHosts_NeverMatches_AndAPlaceholderSerialNeverMatches()
    {
        var one = AHost("PC-0001", "SERIAL0001");
        var two = AHost("pc-0001.example.com", "SERIAL0002");
        var placeholder = AHost("PC-0003", "To Be Filled By O.E.M.");
        var match = Build([one, two, placeholder], [ADevice("d1", "PC-0001"), ADevice("d3", "other", "To Be Filled By O.E.M.")]);

        Assert.Null(match.HostFor(ADevice("d1", "PC-0001")));
        Assert.Null(match.HostFor(ADevice("d3", "other", "To Be Filled By O.E.M.")));
        // And the other way: neither of the two hosts claims a device by the name they share.
        Assert.Null(match.DeviceFor(one));
        Assert.Null(match.DeviceFor(two));
        Assert.Null(match.DeviceFor(placeholder));
    }

    [Fact]
    public void AHost_FindsItsDevice_ByCurrentAid_ThenHistory_ThenSerial_ThenName()
    {
        var host = AHost("PC-0001", "SERIAL0001");
        var byAid = ADevice("aid-1", "x", "Y1");
        var byHistory = ADevice("aid-old", "x", "Y2");
        var bySerial = ADevice("aid-3", "x", "SERIAL0001");
        var byName = ADevice("aid-4", "pc-0001.corp.example.com", "Y4");

        Assert.Same(byAid, Build([host], [byName, bySerial, byHistory, byAid], [Falcon(host.Id, "aid-1")], [History(host.Id, "aid-old")]).DeviceFor(host));
        Assert.Same(byHistory, Build([host], [byName, bySerial, byHistory], null, [History(host.Id, "aid-old")]).DeviceFor(host));
        Assert.Same(bySerial, Build([host], [byName, bySerial]).DeviceFor(host));
        Assert.Same(byName, Build([host], [byName]).DeviceFor(host));
        Assert.Null(Build([host], []).DeviceFor(host));
    }

    [Fact]
    public void WhenSeveralDevicesQualify_TheLatestSeenWins()
    {
        var host = AHost("PC-0001", "SERIAL0001");
        var older = ADevice("aid-a", "pc-0001", "SERIAL0001", Now.AddDays(-5));
        var newer = ADevice("aid-b", "pc-0001", "SERIAL0001", Now.AddDays(-1));
        Assert.Same(newer, Build([host], [older, newer]).DeviceFor(host));

        var twoOld = Build([host], [older, newer], null, [History(host.Id, "aid-a"), History(host.Id, "aid-b")]);
        Assert.Same(newer, twoOld.DeviceFor(host));
    }

    [Fact]
    public void AnAidOfAnotherProvider_IsIgnored()
    {
        var host = AHost("PC-0001", "SERIAL0001");
        var other = HostSecurityAgentDeviceId.Create(host.Id, "some_other_tool", "aid-1", Now);
        Assert.Null(Build([host], [ADevice("aid-1")], null, [other]).HostFor(ADevice("aid-1")));
    }
}
