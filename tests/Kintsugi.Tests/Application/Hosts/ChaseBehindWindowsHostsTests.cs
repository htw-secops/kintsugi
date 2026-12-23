using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.Hosts.Commands.ChaseBehindWindowsHosts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Hosts;

public class ChaseBehindWindowsHostsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<IWindowsPatchBaselineRepository> _baselines = new();
    private readonly Mock<IPatchFailureRepository> _failures = new();
    private readonly Mock<IForcedPatchRunRepository> _runs = new();
    private readonly Mock<ILogCollectionRepository> _collections = new();
    private readonly Mock<IDeviceInvestigationRepository> _investigations = new();
    private readonly Mock<IHostEventRecorder> _events = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();

    private readonly List<PatchFailure> _outstanding = [];
    private readonly List<ForcedPatchRun> _unexpired = [];
    private readonly List<ForcedPatchRun> _added = [];
    private readonly List<LogCollection> _requested = [];
    private ForcedPatchRun? _latestCollected;
    private LogCollection? _open;
    private bool _repairInstallRecently;
    private Host _pc = default!;
    private DateTimeOffset _effective = Now.AddDays(-5);
    private DeviceInvestigationSettings? _settings = DeviceInvestigationSettings.Create(true, null, null);

    public ChaseBehindWindowsHostsTests()
    {
        Pc(); // a PC five days behind, seen now: DUE past the three days
        _hosts.Setup(h => h.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => [_pc]);
        _baselines.Setup(b => b.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [WindowsPatchBaseline.Create("26200", 9974, _effective)]);
        _failures.Setup(f => f.GetAllOutstandingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _outstanding);
        _investigations.Setup(i => i.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _settings);
        _runs.Setup(r => r.GetUnexpiredForHostAsync(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _unexpired);
        _runs.Setup(r => r.GetLatestCollectedAsync(It.IsAny<Guid>(), "Windows", It.IsAny<CancellationToken>())).ReturnsAsync(() => _latestCollected);
        _runs.Setup(r => r.AddAsync(It.IsAny<ForcedPatchRun>(), It.IsAny<CancellationToken>()))
            .Callback<ForcedPatchRun, CancellationToken>((run, _) => _added.Add(run));
        _collections.Setup(c => c.HasRepairInstallSinceAsync(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _repairInstallRecently);
        _collections.Setup(c => c.GetOpenForHostAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _open);
        _collections.Setup(c => c.AddAsync(It.IsAny<LogCollection>(), It.IsAny<CancellationToken>()))
            .Callback<LogCollection, CancellationToken>((c, _) => _requested.Add(c));
    }

    private void Pc(string os = "Windows 11 Pro", string version = "26200.9000", DateTimeOffset? lastSeen = null)
    {
        _pc = new Host("pc", "SERIAL", os, operatingSystemVersionId: version);
        _pc.RecordHeartbeat(HostStatus.Online);
        SetLastSeen(lastSeen ?? Now);
    }

    private void SetLastSeen(DateTimeOffset at) =>
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(_pc, at);

    private readonly List<SnipeItAssetSnapshot> _snipe = [];

    private Task<int> Run() =>
        new ChaseBehindWindowsHostsCommandHandler(
            _hosts.Object, _baselines.Object, _failures.Object, _runs.Object, _collections.Object, _investigations.Object, _events.Object, _unitOfWork.Object,
            CoverageTestSupport.SnipeAssets(_snipe.ToArray()))
            .Handle(new ChaseBehindWindowsHostsCommand(), CancellationToken.None);

    private static ForcedPatchRun WindowsRun(DateTimeOffset requested, DateTimeOffset? collected = null)
    {
        var run = ForcedPatchRun.Request(Guid.NewGuid(), "Windows", "Windows", requested, ForcedPatchRun.DefaultLifetime);
        if (collected is not null) run.MarkCollected(collected.Value);
        return run;
    }

    private void Scan(int found, DateTimeOffset at) =>
        _pc.RecordWindowsUpdate(new WindowsUpdateReport(Scan: new WindowsUpdateScan(at, 0, found)));

    private void RaisedOne()
    {
        var run = Assert.Single(_added);
        Assert.Equal((_pc.Id, "Windows", "Windows"), (run.HostId, run.ApplicationName, run.Platform));
        _events.Verify(e => e.PatchNowRequestedAsync(_pc.Id, "Windows", ChaseBehindWindowsHostsCommand.Requester, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()));
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // ---- raised

    [Fact]
    public async Task DuePastThreeDays_IsRaised() { Assert.Equal(1, await Run()); RaisedOne(); }

    [Fact]
    public async Task NonCompliant_IsRaised()
    {
        _effective = Now.AddDays(-20);
        Assert.Equal(1, await Run());
        RaisedOne();
    }

    [Fact]
    public async Task DetectionMismatch_IsRaised()
    {
        _effective = Now.AddDays(-1); // DUE and under three days, but the scan found nothing
        Scan(0, Now.AddHours(-2));
        Assert.Equal(1, await Run());
        RaisedOne();
    }

    [Fact]
    public async Task ADueHostExactlyThreeDaysAfterTheBaseline_IsRaised()
    {
        _effective = Now.AddDays(-3).AddMinutes(-1);
        Assert.Equal(1, await Run());
    }

    [Fact]
    public async Task APcBackAfterTwentyDaysOffline_IsRaisedAtItsFirstCheckIn()
    {
        // It was off for 20 days and was seen again just now, so it is reachable and its verdict is judged afresh.
        _effective = Now.AddDays(-20);
        SetLastSeen(Now);
        Assert.Equal(1, await Run());
        RaisedOne();
    }

    [Fact]
    public async Task AnEarlierRunThatExpired_IsRaisedAgain()
    {
        // GetUnexpiredForHost returns nothing for it: the next pass is the 24-hour re-send.
        Assert.Equal(1, await Run());
    }

    // ---- not raised

    [Fact]
    public async Task DueTwoDaysAfterTheBaseline_IsLeftToTheAgent()
    {
        _effective = Now.AddDays(-2);
        Assert.Equal(0, await Run());
        Assert.Empty(_added);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- IP-1343: stock

    [Fact]
    public async Task DueTwoDaysAfterTheBaseline_ReadyStockIsRaisedAtOnce()
    {
        _effective = Now.AddDays(-2);
        _snipe.Add(SnipeItAssetSnapshot.Create(1, "SERIAL", "TAG-1", "Model", "A status", "deployable", false, 12, false, Now));

        Assert.Equal(1, await Run());
        RaisedOne();
    }

    [Fact]
    public async Task DueTwoDaysAfterTheBaseline_RetiringStockAndCheckedOutPcsKeepTheThreeDays()
    {
        _effective = Now.AddDays(-2);
        _snipe.Add(SnipeItAssetSnapshot.Create(1, "SERIAL", "TAG-1", "Model", "A status", "pending", false, 12, false, Now));
        Assert.Equal(0, await Run());

        _snipe.Clear();
        _snipe.Add(SnipeItAssetSnapshot.Create(1, "SERIAL", "TAG-1", "Model", "A status", "deployable", false, 12, true, Now));
        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task RetiringStock_IsChasedLikeAnyPcOnceItIsPastTheThreeDays()
    {
        _snipe.Add(SnipeItAssetSnapshot.Create(1, "SERIAL", "TAG-1", "Model", "A status", "archived", false, 12, false, Now));

        Assert.Equal(1, await Run());
    }

    [Fact]
    public async Task RebootRequired_IsLeftToTheRestartPass()
    {
        _pc.RecordRestartState(true, "update", Now.AddHours(-1));
        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task Compliant_IsNotRaised()
    {
        Pc(version: "26200.9974");
        Assert.Equal(0, await Run());
    }

    [Theory]
    [InlineData("Windows Server 2022")]
    [InlineData("Ubuntu 24.04")]
    public async Task ServersAndOtherSystems_AreNotRaised(string os)
    {
        Pc(os);
        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task ADetectedServerWithAClientName_IsNotRaised()
    {
        _pc.RecordRole(true);
        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task AHostInMaintenance_IsNotRaised()
    {
        _pc.StartMaintenance(Now, Now.AddDays(1), "test");
        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task AHostLastSeenTwoDaysAgo_IsNotRaised()
    {
        SetLastSeen(Now.AddDays(-2));
        Assert.Equal(0, await Run());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnexpiredRun_CollectedOrNot_IsNotRaisedOver(bool collected)
    {
        _unexpired.Add(WindowsRun(Now.AddHours(-3), collected ? Now.AddHours(-2) : null));
        Assert.Equal(0, await Run());
        Assert.Empty(_added);
    }

    [Fact]
    public async Task AnUnexpiredRunForAnApplication_DoesNotBlockTheOsRun()
    {
        _unexpired.Add(ForcedPatchRun.Request(_pc.Id, "7-Zip", "pm:winget", Now, ForcedPatchRun.DefaultLifetime));
        Assert.Equal(1, await Run());
    }

    [Fact]
    public async Task AnOutstandingDiskSpaceFailure_IsNotRaisedOver()
    {
        _outstanding.Add(PatchFailure.Open(_pc.Id, "Windows", null, null, null, "0x80070070 not enough space on the system drive", Now.AddDays(-1)));
        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task AFeatureUpgradeRetryPaused_IsNotRaised()
    {
        var since = Now.AddHours(-5).ToUnixTimeSeconds();
        _pc.RecordWindowsUpdateState("{\"pendingFeatureUpgrade\":{\"target\":\"25H2\",\"retryPausedSince\":" + since + "}}");
        Assert.Equal(0, await Run());
    }

    // ---- the repair install escalation

    private void Mismatch()
    {
        _effective = Now.AddDays(-10);
        Scan(0, Now.AddHours(-3));
        _latestCollected = WindowsRun(Now.AddDays(-3), Now.AddDays(-2));
        _unexpired.Add(WindowsRun(Now.AddHours(-1))); // a fresh run is out: the repair install is a separate request
    }

    private async Task AssertNoRepair()
    {
        Assert.Equal(0, await Run());
        Assert.Empty(_requested);
    }

    [Fact]
    public async Task APersistentMismatch_AsksForOneRepairInstall_AndTheTimelineSaysKintsugiAsked()
    {
        Mismatch();

        Assert.Equal(1, await Run());

        var collection = Assert.Single(_requested);
        Assert.Equal(_pc.Id, collection.HostId);
        Assert.Equal([LogCollection.RepairInstallAction], collection.ActionList);
        Assert.Equal(ChaseBehindWindowsHostsCommand.RepairRequester, collection.RequestedBy);
        _events.Verify(e => e.LogsRequestedAsync(_pc.Id, ChaseBehindWindowsHostsCommand.RepairRequester, It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task ASecondPassWithinFourteenDays_AsksForNoSecondRepairInstall()
    {
        Mismatch();
        Assert.Equal(1, await Run());
        _repairInstallRecently = true;
        _requested.Clear();

        await AssertNoRepair();
    }

    [Fact]
    public async Task NoCollectedRun_NoRepair() { Mismatch(); _latestCollected = null; await AssertNoRepair(); }

    [Fact]
    public async Task ARunCollectedLessThanADayAgo_NoRepair() { Mismatch(); _latestCollected = WindowsRun(Now.AddHours(-3), Now.AddHours(-2)); await AssertNoRepair(); }

    [Fact]
    public async Task ARunCollectedBeforeTheBaseline_NoRepair() { Mismatch(); _latestCollected = WindowsRun(Now.AddDays(-23), Now.AddDays(-22)); await AssertNoRepair(); }

    [Fact]
    public async Task NoSearchSinceTheCollection_NoRepair()
    {
        Mismatch();
        _latestCollected = WindowsRun(Now.AddHours(-30), Now.AddHours(-26)); // the last search (27 hours ago) came before the collection
        Scan(0, Now.AddHours(-27));
        await AssertNoRepair();
    }

    [Fact]
    public async Task AWsusServer_NoRepair()
    {
        Mismatch();
        _pc.RecordWindowsUpdate(new WindowsUpdateReport("http://wsus.example.com", true, Scan: new WindowsUpdateScan(Now.AddHours(-3), 0, 0)));
        await AssertNoRepair();
    }

    [Fact]
    public async Task ADeferral_NoRepair()
    {
        Mismatch();
        _pc.RecordWindowsUpdate(new WindowsUpdateReport(DeferQualityUpdates: true, DeferQualityUpdatesDays: 7, Scan: new WindowsUpdateScan(Now.AddHours(-3), 0, 0)));
        await AssertNoRepair();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task APause_NoRepair(bool quality, bool feature)
    {
        Mismatch();
        _pc.RecordWindowsUpdate(new WindowsUpdateReport(PauseQualityUpdates: quality, PauseFeatureUpdates: feature, Scan: new WindowsUpdateScan(Now.AddHours(-3), 0, 0)));
        await AssertNoRepair();
    }

    [Theory]
    [InlineData("""{"pendingFeatureUpgrade":{"target":"25H2","title":"Feature update to Windows 11, version 25H2"}}""")]
    [InlineData("""{"pendingFeatureUpgrade":{"target":"25H2","installing":true}}""")]
    public async Task AFeatureUpgradeOfferedOrInstalling_NoRepair(string json)
    {
        Mismatch();
        _pc.RecordWindowsUpdateState(json);
        await AssertNoRepair();
    }

    [Fact]
    public async Task WithReinstallWindowsOff_NoRepair()
    {
        Mismatch();
        _settings = DeviceInvestigationSettings.Create(true, null, null, reinstallWindows: false);
        await AssertNoRepair();
    }

    [Fact]
    public async Task WithDeviceInvestigationOff_NoRepair()
    {
        Mismatch();
        _settings = DeviceInvestigationSettings.Create(false, null, null, reinstallWindows: true);
        await AssertNoRepair();
    }

    [Fact]
    public async Task WhileACollectionIsOpen_NoRepair_AndTheNextPassAsksOnceItIsDone()
    {
        Mismatch();
        _open = LogCollection.Request(_pc.Id, "someone", 7, LogCollectionDetail.WarningsAndErrors, Now.AddMinutes(-5));
        await AssertNoRepair();

        _open = null;
        Assert.Equal(1, await Run());
        Assert.Single(_requested);
    }

    [Fact]
    public async Task OnlyAMismatch_IsEverRepaired()
    {
        Mismatch();
        Scan(3, Now.AddHours(-3)); // the scan found updates: DUE or NON_COMPLIANT, not a mismatch
        Assert.Empty(_requested);
        await Run();
        Assert.Empty(_requested);
    }
}
