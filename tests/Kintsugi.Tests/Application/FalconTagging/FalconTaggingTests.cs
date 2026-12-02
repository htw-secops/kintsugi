using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.FalconTagging;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Application.FalconTagging;

public class FalconTaggingTests
{
    private const string Aid = "0123456789abcdef0123456789abcdef";

    private sealed class Clock : TimeProvider
    {
        // Real "now": a host's LastSeenUtc is set from the real clock, and a host not seen for 7 days has no verdict.
        public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Repo : IFalconTagRepository
    {
        public FalconTagPolicy? Policy { get; set; }
        public List<HostFalconTag> Rows { get; } = [];
        public Task<FalconTagPolicy?> GetPolicyAsync(CancellationToken ct) => Task.FromResult(Policy);
        public Task AddPolicyAsync(FalconTagPolicy policy, CancellationToken ct) { Policy = policy; return Task.CompletedTask; }
        public Task<IReadOnlyList<HostFalconTag>> GetAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<HostFalconTag>>(Rows.ToList());
        public Task AddAsync(HostFalconTag row, CancellationToken ct) { Rows.Add(row); return Task.CompletedTask; }
        public void Remove(HostFalconTag row) => Rows.Remove(row);
    }

    private sealed class Tagger : IFalconHostTagger
    {
        public List<(string[] Ids, bool Add)> Calls { get; } = [];
        public bool Down { get; set; }
        /// <summary>Device ids Falcon reports an error for, per direction: the tag is not changed on them.</summary>
        public HashSet<string> RefusedAdd { get; } = [];
        public HashSet<string> RefusedRemove { get; } = [];
        public Task<IReadOnlySet<string>> SetTagAsync(IReadOnlyCollection<string> deviceIds, bool add, CancellationToken ct)
        {
            if (Down)
            {
                throw new ExternalServiceException("Falcon could not be reached.");
            }

            Calls.Add((deviceIds.ToArray(), add));
            var refused = deviceIds.Where(id => (add ? RefusedAdd : RefusedRemove).Contains(id)).ToHashSet();
            return Task.FromResult<IReadOnlySet<string>>(refused);
        }
    }

    private readonly Clock _clock = new();
    private readonly Repo _repo = new();
    private readonly Tagger _tagger = new();
    private readonly List<Host> _hosts = [];
    private readonly List<HostSecurityAgent> _agents = [];

    public FalconTaggingTests()
    {
        _repo.Policy = FalconTagPolicy.Create(true, null, null, null);
    }

    // The November baseline came out 30 days ago with 14 days' grace: a host below 9974 is NON_COMPLIANT, at or above is COMPLIANT.
    private const string Behind = "26200.9000";
    private const string Current = "26200.9974";

    private Host AddHost(string versionId, string? aid = Aid, string name = "pc", string os = "Windows 11")
    {
        var host = new Host(name, "S-" + _hosts.Count, os, operatingSystemVersionId: versionId);
        host.RecordHeartbeat(HostStatus.Online);
        _hosts.Add(host);
        if (aid is not null)
        {
            var agent = HostSecurityAgent.Create(host.Id, "crowdstrike_falcon", _clock.Now);
            agent.Report(SecurityAgentStatus.Ok, null, "7.18", aid, null, _clock.Now, null, _clock.Now);
            _agents.Add(agent);
        }

        return host;
    }

    private HostFalconTag Row(Host host, int? behindDays = null, int? compliantHours = null, string? tagged = null)
    {
        var row = HostFalconTag.Create(host.Id);
        if (behindDays is not null)
        {
            row.Observe(true, _clock.Now.AddDays(-behindDays.Value));
        }

        if (compliantHours is not null)
        {
            row.Observe(false, _clock.Now.AddHours(-compliantHours.Value));
        }

        if (tagged is not null)
        {
            row.MarkTagged(tagged, _clock.Now.AddDays(-9));
        }

        _repo.Rows.Add(row);
        return row;
    }

    private Task<FalconTagRunResult> Run()
    {
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(h => h.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_hosts);
        var agents = new Mock<ISecurityAgentRepository>();
        agents.Setup(a => a.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_agents);
        var baselines = new Mock<IWindowsPatchBaselineRepository>();
        baselines.Setup(b => b.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([WindowsPatchBaseline.Create("26200", 9974, _clock.Now.AddDays(-30))]);
        var handler = new RunFalconTaggingCommandHandler(_repo, _tagger, hosts.Object, agents.Object, baselines.Object, Mock.Of<IUnitOfWork>(), _clock);
        return handler.Handle(new RunFalconTaggingCommand(), default);
    }

    [Fact]
    public async Task NonCompliantForEightDays_IsTagged_OnItsCurrentDeviceId()
    {
        var host = AddHost(Behind);
        Row(host, behindDays: 8);

        var result = await Run();

        var call = Assert.Single(_tagger.Calls);
        Assert.True(call.Add);
        Assert.Equal([Aid], call.Ids);
        Assert.Equal(Aid, _repo.Rows.Single().TaggedDeviceId);
        Assert.Equal(host.Id, Assert.Single(result.Changes).HostId);
        Assert.Equal(1, _repo.Policy!.LastRunTagged);
    }

    [Fact]
    public async Task NonCompliantForThreeDays_IsNotTagged()
    {
        Row(AddHost(Behind), behindDays: 3);

        await Run();

        Assert.Empty(_tagger.Calls);
        Assert.Null(_repo.Rows.Single().TaggedDeviceId);
    }

    [Fact]
    public async Task TheFirstTimeAHostIsSeenBehind_StartsTheClock_AndTagsNothing()
    {
        AddHost(Behind);

        await Run();

        Assert.Empty(_tagger.Calls);
        Assert.NotNull(_repo.Rows.Single().NonCompliantSinceUtc);
    }

    [Fact]
    public async Task BecomingCompliant_RemovesTheTag_OnceConfirmed()
    {
        var host = AddHost(Current);
        Row(host, compliantHours: 25, tagged: Aid);

        await Run();

        var call = Assert.Single(_tagger.Calls);
        Assert.False(call.Add);
        Assert.Equal([Aid], call.Ids);
        Assert.Null(_repo.Rows.Single().TaggedDeviceId);
    }

    [Fact]
    public async Task CompliantForOnlyAnHour_KeepsTheTag_SoADeviceThatFlipsDoesNotFlap()
    {
        var host = AddHost(Current);
        Row(host, compliantHours: 1, tagged: Aid);

        await Run();

        Assert.Empty(_tagger.Calls);
        Assert.Equal(Aid, _repo.Rows.Single().TaggedDeviceId);
    }

    [Fact]
    public async Task ADeviceThatGoesBehindAgainBeforeTheTagCameOff_KeepsItAndIsNotTaggedTwice()
    {
        var host = AddHost(Behind);
        var row = Row(host, compliantHours: 5, tagged: Aid);

        await Run(); // behind again: the compliant clock is cleared, the non-compliant one starts now

        Assert.Empty(_tagger.Calls);
        Assert.Null(row.CompliantSinceUtc);
        Assert.Equal(Aid, row.TaggedDeviceId);
    }

    [Fact]
    public async Task MoreHostsThanTheLimit_TagsNothing_AndRaisesTheProblem()
    {
        // 12 devices in Falcon, 10% = 1 allowed; two qualify.
        for (var i = 0; i < 10; i++)
        {
            AddHost(Current, aid: $"ok{i}", name: $"ok{i}");
        }

        Row(AddHost(Behind, aid: "aid-a", name: "a"), behindDays: 9);
        Row(AddHost(Behind, aid: "aid-b", name: "b"), behindDays: 9);

        var result = await Run();

        Assert.Empty(_tagger.Calls);
        Assert.Contains("Refused to tag 2 devices", result.Problem);
        Assert.Equal(result.Problem, _repo.Policy!.LastProblem);
        Assert.All(_repo.Rows, r => Assert.Null(r.TaggedDeviceId));
    }

    [Fact]
    public async Task TheLimitCountsOnlyWindowsDevices_SinceNothingElseCanBeTagged()
    {
        // 20 Macs and 2 Windows PCs in Falcon. Counted over all 22 devices the limit is 2 and both PCs would be tagged;
        // counted over the 2 Windows PCs it is 1, so tagging both is refused.
        for (var i = 0; i < 20; i++)
        {
            AddHost(Current, aid: $"mac{i}", name: $"mac{i}", os: "macOS 15");
        }

        Row(AddHost(Behind, aid: "aid-a", name: "a"), behindDays: 9);
        Row(AddHost(Behind, aid: "aid-b", name: "b"), behindDays: 9);

        var result = await Run();

        Assert.Empty(_tagger.Calls);
        Assert.Contains("Refused to tag 2 devices", result.Problem);
        Assert.Contains("2 Windows devices", result.Problem);
    }

    [Fact]
    public async Task TheLimitNeverBlocksRemovingATag()
    {
        for (var i = 0; i < 10; i++)
        {
            AddHost(Current, aid: $"ok{i}", name: $"ok{i}");
        }

        Row(AddHost(Behind, aid: "aid-a", name: "a"), behindDays: 9);
        Row(AddHost(Behind, aid: "aid-b", name: "b"), behindDays: 9);
        var fixedHost = AddHost(Current, aid: "aid-c", name: "c");
        Row(fixedHost, compliantHours: 30, tagged: "aid-c");

        var result = await Run();

        var call = Assert.Single(_tagger.Calls);
        Assert.False(call.Add);
        Assert.Equal(["aid-c"], call.Ids);
        Assert.NotNull(result.Problem);
    }

    [Fact]
    public async Task ASingleTestHostInASmallFleet_CanStillBeTagged()
    {
        Row(AddHost(Behind), behindDays: 9);

        var result = await Run();

        Assert.Null(result.Problem);
        Assert.Single(_tagger.Calls);
    }

    [Fact]
    public async Task WhenOff_NothingIsReadOrCalled()
    {
        _repo.Policy = FalconTagPolicy.Create(false, null, null, null);
        Row(AddHost(Behind), behindDays: 30);
        var hosts = new Mock<IHostRepository>(MockBehavior.Strict);
        var agents = new Mock<ISecurityAgentRepository>(MockBehavior.Strict);
        var baselines = new Mock<IWindowsPatchBaselineRepository>(MockBehavior.Strict);
        var tagger = new Mock<IFalconHostTagger>(MockBehavior.Strict);
        var handler = new RunFalconTaggingCommandHandler(_repo, tagger.Object, hosts.Object, agents.Object, baselines.Object, Mock.Of<IUnitOfWork>(), _clock);

        var result = await handler.Handle(new RunFalconTaggingCommand(), default);

        Assert.False(result.Ran);
        Assert.Null(_repo.Rows.Single().TaggedDeviceId);
    }

    [Fact]
    public async Task NoPolicyRowYet_IsTheSameAsOff()
    {
        _repo.Policy = null;
        Row(AddHost(Behind), behindDays: 30);

        var result = await Run();

        Assert.False(result.Ran);
        Assert.Empty(_tagger.Calls);
    }

    [Fact]
    public async Task AChangedDeviceId_MovesTheTag_OnlyTheCurrentIdCarriesIt()
    {
        const string newAid = "fedcba9876543210fedcba9876543210";
        var host = AddHost(Behind, aid: newAid);
        Row(host, behindDays: 12, tagged: Aid);

        await Run();

        Assert.Equal(2, _tagger.Calls.Count);
        Assert.False(_tagger.Calls[0].Add);
        Assert.Equal([Aid], _tagger.Calls[0].Ids);
        Assert.True(_tagger.Calls[1].Add);
        Assert.Equal([newAid], _tagger.Calls[1].Ids);
        Assert.Equal(newAid, _repo.Rows.Single().TaggedDeviceId);
    }

    [Fact]
    public async Task AFailedRemovalOfTheOldTag_DoesNotTagTheNewId_AndTheNextRunTriesBoth()
    {
        const string newAid = "fedcba9876543210fedcba9876543210";
        var host = AddHost(Behind, aid: newAid);
        Row(host, behindDays: 12, tagged: Aid);
        _tagger.RefusedRemove.Add(Aid);

        var first = await Run();

        // The old tag is still on the old id and still remembered, so it is not lost behind a new one.
        Assert.Equal(Aid, _repo.Rows.Single().TaggedDeviceId);
        Assert.DoesNotContain(_tagger.Calls, c => c.Add);
        Assert.Contains("will retry", first.Problem);

        _tagger.RefusedRemove.Clear();
        await Run();
        Assert.Equal(newAid, _repo.Rows.Single().TaggedDeviceId);
    }

    [Fact]
    public async Task OneDeviceFalconRefuses_DoesNotHoldBackTheOthersRemoval()
    {
        const string otherAid = "00112233445566778899aabbccddeeff";
        var gone = AddHost(Current, name: "gone");
        var fine = AddHost(Current, aid: otherAid, name: "fine");
        Row(gone, compliantHours: 100, tagged: Aid);
        Row(fine, compliantHours: 100, tagged: otherAid);
        _tagger.RefusedRemove.Add(Aid);

        var result = await Run();

        var rows = _repo.Rows.ToDictionary(r => r.HostId);
        Assert.Equal(Aid, rows[gone.Id].TaggedDeviceId);
        Assert.Null(rows[fine.Id].TaggedDeviceId);
        Assert.Contains("1 of 2", result.Problem);
    }

    [Fact]
    public async Task AHostWithNoFalconDeviceId_IsNeverTagged()
    {
        Row(AddHost(Behind, aid: null), behindDays: 30);

        await Run();

        Assert.Empty(_tagger.Calls);
    }

    [Fact]
    public async Task ADeletedHost_HasItsTagTakenOff_AndTheRecordForgotten()
    {
        var gone = HostFalconTag.Create(Guid.NewGuid());
        gone.MarkTagged(Aid, _clock.Now.AddDays(-10));
        _repo.Rows.Add(gone);

        await Run();

        var call = Assert.Single(_tagger.Calls);
        Assert.False(call.Add);
        Assert.Empty(_repo.Rows);
    }

    [Fact]
    public async Task WhenFalconFails_NothingIsMarked_AndTheProblemIsKeptForTheNextRun()
    {
        Row(AddHost(Behind), behindDays: 9);
        _tagger.Down = true;

        var result = await Run();

        Assert.Contains("will retry", result.Problem);
        Assert.Null(_repo.Rows.Single().TaggedDeviceId);
        Assert.Empty(result.Changes);

        _tagger.Down = false;
        await Run();
        Assert.Equal(Aid, _repo.Rows.Single().TaggedDeviceId);
        Assert.Null(_repo.Policy!.LastProblem);
    }

    [Fact]
    public async Task TheHostsNeverDecideTheirOwnVerdict_UnknownAndStaleChangeNothing()
    {
        var stale = new Host("old", "S-old", "Windows 11", operatingSystemVersionId: Behind); // never heartbeat: no LastSeen
        _hosts.Add(stale);
        var agent = HostSecurityAgent.Create(stale.Id, "crowdstrike_falcon", _clock.Now);
        agent.Report(SecurityAgentStatus.Ok, null, "7.18", Aid, null, _clock.Now, null, _clock.Now);
        _agents.Add(agent);
        var row = Row(stale, behindDays: 20, tagged: Aid);

        await Run();

        Assert.Empty(_tagger.Calls.Where(c => !c.Add));
        Assert.Equal(Aid, row.TaggedDeviceId);
    }

    [Fact]
    public void ThePolicyIsOffByDefault_AndItsNumbersAreChecked()
    {
        var policy = FalconTagPolicy.Create(false, null, null, null);
        Assert.False(policy.Enabled);
        Assert.Equal(7, policy.ThresholdDays);
        Assert.Equal(10, policy.MaxPercent);
        Assert.Equal(1, policy.AddLimit(5));
        Assert.Equal(70, policy.AddLimit(700));
        Assert.Throws<DomainException>(() => FalconTagPolicy.Create(true, 0, null, null));
        Assert.Throws<DomainException>(() => FalconTagPolicy.Create(true, null, 101, null));
        Assert.Throws<DomainException>(() => FalconTagPolicy.Create(true, null, null, 169));
    }
}
