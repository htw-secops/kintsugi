using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.UpdateDownloads.Commands.ReportUpdateDownloads;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application;

public class ReportUpdateDownloadsCommandHandlerTests
{
    private const string A = "0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a";
    private const string B = "1c7e4a0b-5d2f-4f3c-8b68-3a1d9e2f7c4b";

    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<IHostUpdateDownloadRepository> _downloads = new();
    private readonly Mock<IPatchFailureRepository> _failures = new();
    private readonly Mock<IForcedPatchRunRepository> _forcedRuns = new();
    private readonly Mock<IHostEventRecorder> _events = new();
    private readonly Mock<IUnitOfWork> _unit = new();
    private readonly List<PatchFailure> _outstanding = [];
    private readonly List<ForcedPatchRun> _runs = [];
    private readonly List<ForcedPatchRun> _raised = [];
    private readonly List<HostUpdateDownload> _added = [];
    private readonly List<HostUpdateDownload> _removed = [];
    private readonly List<HostUpdateDownload> _stored = [];
    private readonly Host _host = new("pc", "S1", "Windows 11");

    public ReportUpdateDownloadsCommandHandlerTests()
    {
        _hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _downloads.Setup(r => r.GetForHostAsync(_host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(() => _stored.ToList());
        _downloads.Setup(r => r.AddAsync(It.IsAny<HostUpdateDownload>(), It.IsAny<CancellationToken>()))
            .Callback<HostUpdateDownload, CancellationToken>((d, _) => _added.Add(d)).Returns(Task.CompletedTask);
        _downloads.Setup(r => r.Remove(It.IsAny<HostUpdateDownload>())).Callback<HostUpdateDownload>(_removed.Add);
        _failures.Setup(r => r.GetOutstandingForApplicationAsync(_host.Id, "Windows", It.IsAny<CancellationToken>())).ReturnsAsync(() => _outstanding.ToList());
        _forcedRuns.Setup(r => r.GetUnexpiredForHostAsync(_host.Id, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _runs.ToList());
        _forcedRuns.Setup(r => r.AddAsync(It.IsAny<ForcedPatchRun>(), It.IsAny<CancellationToken>()))
            .Callback<ForcedPatchRun, CancellationToken>((r, _) => _raised.Add(r)).Returns(Task.CompletedTask);
    }

    private ReportUpdateDownloadsCommandHandler Handler() =>
        new(_hosts.Object, _downloads.Object, _failures.Object, _forcedRuns.Object, _events.Object, _unit.Object);

    private static UpdateDownloadInput Ready(string id) => new(id, "2026-11 Security Update (KB5132061)", "READY", null);

    [Fact]
    public async Task AFrameworkOfferPersistsItsServerTimeAcrossReplacementWithoutRenewingIt()
    {
        await Report(Ready(A));
        Assert.Null(_host.LastFrameworkOfferUtc);
        const string title = "2026-12 .NET Framework Security Update (KB5137282)";
        await Report(new UpdateDownloadInput(B, title, "READY", null));
        var at = _added.Single(d => d.UpdateId == B).LastReportedUtc;
        Assert.Equal(at, _host.LastFrameworkOfferUtc);
        _stored.Add(HostUpdateDownload.Create(_host.Id, B, title, UpdateDownloadState.Ready, null, at.AddHours(-1)));
        await Report(Ready(B));
        await Report();
        Assert.Equal(at, _host.LastFrameworkOfferUtc);
        Assert.Empty(_raised);
    }

    [Fact]
    public async Task ARepeatedReport_UpdatesTheRowInPlaceAndMovesChangedUtcOnlyWhenTheStateMoved()
    {
        var earlier = DateTimeOffset.UtcNow.AddHours(-2);
        var row = HostUpdateDownload.Create(_host.Id, A, "KB5132061", UpdateDownloadState.Downloading, null, earlier);
        _stored.Add(row);

        await Handler().Handle(new ReportUpdateDownloadsCommand("S1", [new(A, "KB5132061", "DOWNLOADING", null)]), CancellationToken.None);
        Assert.Equal(earlier, row.LastChangedUtc);
        Assert.True(row.LastReportedUtc > earlier);

        await Handler().Handle(new ReportUpdateDownloadsCommand("S1", [Ready(A)]), CancellationToken.None);
        Assert.Equal(UpdateDownloadState.Ready, row.State);
        Assert.True(row.LastChangedUtc > earlier);
        Assert.Empty(_added);
        Assert.Empty(_removed);
    }

    [Fact]
    public async Task ANewUpdateIsAdded_WithItsFailureCodeOrBlockedReason()
    {
        var count = await Handler().Handle(
            new ReportUpdateDownloadsCommand("S1", [new(A, "KB1", "FAILED", "0x80240022"), new(B.ToUpperInvariant(), "KB2", "BLOCKED", "low_disk")]),
            CancellationToken.None);

        Assert.Equal(2, count);
        Assert.Equal([UpdateDownloadState.Failed, UpdateDownloadState.Blocked], _added.Select(d => d.State));
        Assert.Equal(["0x80240022", "low_disk"], _added.Select(d => d.Detail));
        Assert.Equal(B, _added[1].UpdateId);
        _unit.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The report is the whole current list: an update not in it was installed or superseded.</summary>
    [Fact]
    public async Task AnUpdateMissingFromTheReport_IsRemoved_AndAnEmptyReportClearsTheHost()
    {
        var a = HostUpdateDownload.Create(_host.Id, A, "KB1", UpdateDownloadState.Ready, null, DateTimeOffset.UtcNow);
        var b = HostUpdateDownload.Create(_host.Id, B, "KB2", UpdateDownloadState.Ready, null, DateTimeOffset.UtcNow);
        _stored.AddRange([a, b]);

        await Handler().Handle(new ReportUpdateDownloadsCommand("S1", [Ready(A)]), CancellationToken.None);
        Assert.Equal([b], _removed);

        _removed.Clear();
        await Handler().Handle(new ReportUpdateDownloadsCommand("S1", []), CancellationToken.None);
        Assert.Equal(2, _removed.Count);
    }

    private static readonly DateTimeOffset FailedAt = DateTimeOffset.UtcNow.AddHours(-3);

    private void LowOnDiskLastHour() =>
        _stored.Add(HostUpdateDownload.Create(_host.Id, A, "KB5132061", UpdateDownloadState.Blocked, "low_disk", DateTimeOffset.UtcNow.AddHours(-1)));

    private void FailedWindowsUpdate(string details = "install result code 4, 0x80070070: 2026-11 Cumulative Update") =>
        _outstanding.Add(PatchFailure.Open(_host.Id, "Windows", "Windows", null, null, details, FailedAt));

    private Task Report(params UpdateDownloadInput[] updates) => Handler().Handle(new ReportUpdateDownloadsCommand("S1", updates), CancellationToken.None);

    private static UpdateDownloadInput Downloading(string id) => new(id, "KB5132061", "DOWNLOADING", null);

    /// <summary>The device on 8 Dec 2026: Windows failed for disk space, somebody cleaned the disk, and nothing tried again until
    /// a person pressed Patch now. The agent's next download report shows the room, so the server presses it.</summary>
    [Fact]
    public async Task TheDiskGoingFromLowToRoom_SendsPatchNowForAWindowsUpdateThatFailedForDiskSpace()
    {
        LowOnDiskLastHour();
        FailedWindowsUpdate();

        await Report(Downloading(A));

        var run = Assert.Single(_raised);
        Assert.Equal(("Windows", "Windows"), (run.ApplicationName, run.Platform));
        Assert.True(run.IsCollectableAt(DateTimeOffset.UtcNow));
        _events.Verify(e => e.PatchNowRequestedAsync(
            _host.Id, "Windows", ReportUpdateDownloadsCommandHandler.DiskFreedRequester, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
        _unit.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Held back on battery or a metered network is decided after the disk check, so it is room too.</summary>
    [Theory]
    [InlineData("FAILED", "0x80240022")]
    [InlineData("BLOCKED", "low_battery")]
    [InlineData("BLOCKED", "metered")]
    public async Task AnyStateTheAgentOnlyWritesAfterItsDiskCheck_CountsAsRoom(string state, string detail)
    {
        LowOnDiskLastHour();
        FailedWindowsUpdate();

        await Report(new UpdateDownloadInput(B, "KB2", state, detail));

        Assert.Single(_raised);
    }

    [Fact]
    public async Task NothingIsSent_WhileTheDiskIsStillLow_OrWhenOnlyReadyUpdatesSayNothingAboutIt()
    {
        LowOnDiskLastHour();
        FailedWindowsUpdate();

        await Report(new UpdateDownloadInput(A, "KB5132061", "BLOCKED", "low_disk"));
        await Report(Ready(B), new UpdateDownloadInput(A, "KB5132061", "BLOCKED", "low_disk"));
        await Report(Ready(A));

        Assert.Empty(_raised);
    }

    /// <summary>Only the change from low to room: a disk with room to download and not to install would otherwise be retried
    /// every hour, each time with a warning on the person's screen.</summary>
    [Fact]
    public async Task NothingIsSent_WhenTheDiskWasNotLowBefore()
    {
        _stored.Add(HostUpdateDownload.Create(_host.Id, A, "KB5132061", UpdateDownloadState.Downloading, null, DateTimeOffset.UtcNow.AddHours(-1)));
        FailedWindowsUpdate();

        await Report(Downloading(A));

        Assert.Empty(_raised);
    }

    [Fact]
    public async Task NothingIsSent_WhenTheWindowsFailureIsNotTheDiskSpaceOne()
    {
        LowOnDiskLastHour();
        FailedWindowsUpdate("install result code 4, 0x80240fff: restart required");

        await Report(Downloading(A));

        Assert.Empty(_raised);
        _events.Verify(e => e.PatchNowRequestedAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task NothingIsSent_WhenAPatchNowIsAlreadyWaiting_OrWasSentSinceTheFailure()
    {
        LowOnDiskLastHour();
        FailedWindowsUpdate();
        _runs.Add(ForcedPatchRun.Request(_host.Id, "Windows", "Windows", FailedAt.AddHours(-1), ForcedPatchRun.DefaultLifetime));

        await Report(Downloading(A));
        Assert.Empty(_raised);

        _runs[0] = ForcedPatchRun.Request(_host.Id, "Windows", "Windows", FailedAt.AddHours(1), ForcedPatchRun.DefaultLifetime);
        _runs[0].MarkCollected(FailedAt.AddHours(1));
        _stored[0].Report("KB5132061", UpdateDownloadState.Blocked, "low_disk", DateTimeOffset.UtcNow);
        await Report(Downloading(A));
        Assert.Empty(_raised);

        // One collected before the failure is the attempt that failed, so a retry is still due.
        _runs[0] = ForcedPatchRun.Request(_host.Id, "Windows", "Windows", FailedAt.AddHours(-1), ForcedPatchRun.DefaultLifetime);
        _runs[0].MarkCollected(FailedAt.AddHours(-1));
        _stored[0].Report("KB5132061", UpdateDownloadState.Blocked, "low_disk", DateTimeOffset.UtcNow);
        await Report(Downloading(A));
        Assert.Single(_raised);
    }

    [Fact]
    public async Task NothingIsSent_ToAHostInMaintenance_ThoughItsFreeSpaceIsStillNoted()
    {
        LowOnDiskLastHour();
        FailedWindowsUpdate();
        _host.StartMaintenance(DateTimeOffset.UtcNow.AddHours(-1), null, "rebuilding");

        await ReportFree(12 * GB, Downloading(A));

        Assert.Empty(_raised);
        Assert.Equal(12 * GB, _outstanding[0].LeastFreeBytesSinceFailure);
    }

    private const long GB = 1024L * 1024 * 1024;

    private Task ReportFree(long freeBytes, params UpdateDownloadInput[] updates) =>
        Handler().Handle(new ReportUpdateDownloadsCommand("S1", updates, freeBytes), CancellationToken.None);

    /// <summary>The gap the low_disk word leaves: the install failed with 12 GB free, past the agent's 10 GB line, so no
    /// report ever said low_disk. Freeing 5 GB more than the least seen since the failure is what retries it.</summary>
    [Fact]
    public async Task ADiskPastTheLowDiskLine_IsRetriedOnceItsFreeSpaceRisesByFiveGb()
    {
        FailedWindowsUpdate();

        await ReportFree(12 * GB, Downloading(A));
        Assert.Empty(_raised);

        await ReportFree(17 * GB - 1, Downloading(A));
        Assert.Empty(_raised);

        await ReportFree(17 * GB, Downloading(A));
        var run = Assert.Single(_raised);
        Assert.Equal(("Windows", "Windows"), (run.ApplicationName, run.Platform));
        _events.Verify(e => e.PatchNowRequestedAsync(
            _host.Id, "Windows", ReportUpdateDownloadsCommandHandler.DiskFreedRequester, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Against the least since the failure, not the last report: space Windows took back since lowers the bar it
    /// is measured from, and the first report after a failure only sets it, whatever it says.</summary>
    [Fact]
    public async Task TheRiseIsMeasuredFromTheLeastFreeSpaceSinceTheFailure()
    {
        FailedWindowsUpdate();

        await ReportFree(40 * GB);
        await ReportFree(8 * GB);
        await ReportFree(12 * GB);
        Assert.Empty(_raised);
        Assert.Equal(8 * GB, _outstanding[0].LeastFreeBytesSinceFailure);

        await ReportFree(13 * GB);
        Assert.Single(_raised);
    }

    /// <summary>Once a retry is sent the count starts again, so a retry that reports nothing back is not sent again each day
    /// when its run expires: the next one needs another 5 GB freed after it.</summary>
    [Fact]
    public async Task SendingARetry_StartsTheCountAgain()
    {
        FailedWindowsUpdate();
        await ReportFree(8 * GB);
        await ReportFree(14 * GB);
        Assert.Single(_raised);
        Assert.Null(_outstanding[0].LeastFreeBytesSinceFailure);

        // Its run expired with nothing reported: the server no longer sees it.
        await ReportFree(14 * GB);
        await ReportFree(18 * GB);
        Assert.Single(_raised);

        await ReportFree(19 * GB);
        Assert.Equal(2, _raised.Count);
    }

    [Fact]
    public async Task FreeSpaceIsNotKept_ForAWindowsFailureThatIsNotTheDiskSpaceOne()
    {
        FailedWindowsUpdate("install result code 4, 0x80240fff: restart required");

        await ReportFree(10 * GB);
        await ReportFree(30 * GB);

        Assert.Empty(_raised);
        Assert.Null(_outstanding[0].LeastFreeBytesSinceFailure);
    }

    /// <summary>A retry that fails again starts the count again: the space measured before it says nothing about what the
    /// next try needs, so a disk with room to download and not to install is not sent a forced update every hour.</summary>
    [Fact]
    public async Task AnotherFailure_ForgetsTheFreeSpaceMeasuredBeforeIt()
    {
        FailedWindowsUpdate();
        await ReportFree(8 * GB);
        await ReportFree(14 * GB);
        Assert.Single(_raised);

        // The retry was collected, ran and failed the same way.
        var retry = _raised.Single();
        retry.MarkCollected(DateTimeOffset.UtcNow);
        _runs.Add(retry);
        _raised.Clear();
        _outstanding[0].RecordAnotherFailure("Windows", null, null, "install result code 4, 0x80070070: again", DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Null(_outstanding[0].LeastFreeBytesSinceFailure);

        await ReportFree(14 * GB);
        await ReportFree(16 * GB);
        Assert.Empty(_raised);

        await ReportFree(19 * GB);
        Assert.Single(_raised);
    }

    [Fact]
    public async Task AnUnknownHost_IsNotFound_AndNothingIsSaved()
    {
        await Assert.ThrowsAsync<NotFoundException>(() =>
            Handler().Handle(new ReportUpdateDownloadsCommand("NOPE", [Ready(A)]), CancellationToken.None));

        _unit.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
}

public class ReportUpdateDownloadsCommandValidatorTests
{
    private const string A = "0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a";
    private readonly ReportUpdateDownloadsCommandValidator _validator = new();

    private bool Valid(params UpdateDownloadInput[] updates) => _validator.Validate(new ReportUpdateDownloadsCommand("S1", updates)).IsValid;

    [Theory]
    [InlineData("NOT_STARTED", null)]
    [InlineData("DOWNLOADING", null)]
    [InlineData("READY", null)]
    [InlineData("FAILED", "0x80240022")]
    [InlineData("BLOCKED", "metered")]
    [InlineData("BLOCKED", "low_disk")]
    [InlineData("BLOCKED", "low_battery")]
    public void EveryStateTheAgentSends_IsAccepted(string state, string? detail) => Assert.True(Valid(new UpdateDownloadInput(A, "KB1", state, detail)));

    [Theory]
    [InlineData("INSTALLED", null)]
    [InlineData("READY", "0x80240022")]
    [InlineData("FAILED", null)]
    [InlineData("FAILED", "not a code")]
    [InlineData("BLOCKED", null)]
    [InlineData("BLOCKED", "<script>")]
    public void AnUnknownStateOrADetailThatDoesNotFitIt_IsRefused(string state, string? detail) => Assert.False(Valid(new UpdateDownloadInput(A, "KB1", state, detail)));

    [Fact]
    public void BadIds_EmptyTitles_AndDuplicatesAreRefused()
    {
        Assert.False(Valid(new UpdateDownloadInput("x');Remove-Item C:\\", "KB1", "READY", null)));
        Assert.False(Valid(new UpdateDownloadInput(A, "", "READY", null)));
        Assert.False(Valid(new UpdateDownloadInput(A, new string('x', HostUpdateDownload.MaxTitleLength + 1), "READY", null)));
        Assert.False(Valid(new UpdateDownloadInput(A, "KB1", "READY", null), new UpdateDownloadInput(A.ToUpperInvariant(), "KB1", "READY", null)));
    }

    [Fact]
    public void FreeSpaceIsOptional_ButNeverNegative()
    {
        Assert.True(_validator.Validate(new ReportUpdateDownloadsCommand("S1", [], 0)).IsValid);
        Assert.True(_validator.Validate(new ReportUpdateDownloadsCommand("S1", [], null)).IsValid, "an agent before 0.81.0 sends none");
        Assert.False(_validator.Validate(new ReportUpdateDownloadsCommand("S1", [], -1)).IsValid);
    }

    [Fact]
    public void ThereIsACapOnHowManyUpdatesOneReportMayCarry()
    {
        var many = Enumerable.Range(0, ReportUpdateDownloadsCommandValidator.MaxUpdates + 1)
            .Select(_ => new UpdateDownloadInput(Guid.NewGuid().ToString(), "KB", "READY", null)).ToArray();

        Assert.False(Valid(many));
        Assert.True(Valid(many.Take(ReportUpdateDownloadsCommandValidator.MaxUpdates).ToArray()));
        Assert.True(Valid(), "an empty list is how a host says nothing is pending");
    }

    /// <summary>The words the agent sends are the enum's names in upper snake case, so a state added to one
    /// side and not the other is caught here.</summary>
    [Fact]
    public void EveryDownloadState_HasAWireName()
    {
        Assert.Equal(Enum.GetValues<UpdateDownloadState>().Order(), ReportUpdateDownloadsCommandValidator.WireNames.Values.Order());
    }
}
