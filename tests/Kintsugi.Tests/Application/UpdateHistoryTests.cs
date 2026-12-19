using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.UpdateHistory;
using Kintsugi.Application.PatchFailures.Commands.ReportPatchFailure;
using Kintsugi.Application.UpdateHistory.Commands.ReportUpdateHistory;
using Kintsugi.Application.UpdateHistory.Queries.GetUpdateHistory;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application;

public class UpdateHistoryTests
{
    private const string Retryable = "0x80999999";
    private const string Id = "0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a";

    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<IHostUpdateHistoryRepository> _history = new();
    private readonly Mock<IUnitOfWork> _unit = new();
    private readonly Mock<MediatR.ISender> _sender = new();
    private readonly Mock<IPatchFailureRepository> _failures = new();
    private readonly Mock<IForcedPatchRunRepository> _forcedRuns = new();
    private readonly Mock<IHostEventRecorder> _events = new();
    private readonly Mock<IHostEventRepository> _timeline = new();
    private readonly List<HostEvent> _tries = [];
    private readonly List<PatchFailure> _outstanding = [];
    private readonly List<ForcedPatchRun> _raised = [];
    private readonly List<ForcedPatchRun> _live = [];
    private readonly List<HostUpdateHistoryEntry> _stored = [];
    private readonly List<HostUpdateHistoryEntry> _removed = [];
    private readonly Host _host = new("pc", "S1", "Windows 11", operatingSystemUpdateAvailable: true);

    public UpdateHistoryTests()
    {
        _hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _hosts.Setup(r => r.GetByIdAsync(_host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _history.Setup(r => r.GetForHostAsync(_host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(() => _stored.ToList());
        _history.Setup(r => r.AddAsync(It.IsAny<HostUpdateHistoryEntry>(), It.IsAny<CancellationToken>()))
            .Callback<HostUpdateHistoryEntry, CancellationToken>((e, _) => _stored.Add(e)).Returns(Task.CompletedTask);
        _failures.Setup(r => r.GetOutstandingForApplicationAsync(_host.Id, "Windows", It.IsAny<CancellationToken>())).ReturnsAsync(() => _outstanding.ToList());
        _forcedRuns.Setup(r => r.GetUnexpiredForHostAsync(_host.Id, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _live.ToList());
        _forcedRuns.Setup(r => r.AddAsync(It.IsAny<ForcedPatchRun>(), It.IsAny<CancellationToken>()))
            .Callback<ForcedPatchRun, CancellationToken>((r, _) => _raised.Add(r)).Returns(Task.CompletedTask);
        _timeline.Setup(r => r.GetForHostAsync(_host.Id, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _tries.ToList());
        _history.Setup(r => r.Remove(It.IsAny<HostUpdateHistoryEntry>())).Callback<HostUpdateHistoryEntry>(e => { _removed.Add(e); _stored.Remove(e); });
    }

    private ReportUpdateHistoryCommandHandler Report() =>
        new(_hosts.Object, _history.Object, _unit.Object, new UpdateHistoryFailureSync(_sender.Object, _failures.Object, _forcedRuns.Object, _events.Object, _timeline.Object));

    private static UpdateHistoryInput Entry(string title, string result = "SUCCEEDED", string? code = null, string? id = Id) =>
        new(new DateTimeOffset(2026, 12, 13, 3, 12, 0, TimeSpan.Zero), id, title, "INSTALL", result, code);

    [Fact]
    public async Task AReport_ReplacesTheHostsRowsWithTheNewList()
    {
        await Report().Handle(new ReportUpdateHistoryCommand("S1", [Entry("KB1"), Entry("KB2")]), CancellationToken.None);
        await Report().Handle(new ReportUpdateHistoryCommand("S1", [Entry("KB3", "FAILED", "0x80070070")]), CancellationToken.None);

        var only = Assert.Single(_stored);
        Assert.Equal("KB3", only.Title);
        Assert.Equal(UpdateHistoryResult.Failed, only.Result);
        Assert.Equal("0x80070070", only.ErrorCode);
        Assert.Equal(2, _removed.Count);
    }

    [Fact]
    public async Task AnUnknownSerial_IsNotFound()
    {
        await Assert.ThrowsAsync<NotFoundException>(() =>
            Report().Handle(new ReportUpdateHistoryCommand("NOPE", [Entry("KB1")]), CancellationToken.None));
    }

    [Theory]
    [InlineData("26100.1250", "SUCCEEDED", null, true)]
    [InlineData("26100.1251", "SUCCEEDED", null, false)]
    [InlineData(null, "SUCCEEDED", null, false)]
    [InlineData("26100.1250", "SUCCEEDED_WITH_ERRORS", null, false)]
    [InlineData("26100.1250", "SUCCEEDED", "0x00000001", false)]
    public async Task InstalledEvidenceRequiresTheRegisteredBuildAndIsReplacedWithHistory(
        string? build, string result, string? error, bool accepted)
    {
        _host.Reregister("pc", "Windows 11", null, false, null, operatingSystemVersionId: "26100.1250");
        var input = Entry("2024-01 .NET Framework Security Update (KB5137282)", result, error) with { InstalledOnBuild = build };
        await Report().Handle(new("S1", [input]), CancellationToken.None);
        Assert.Equal(accepted ? build : null, Assert.Single(_stored).InstalledOnBuild);
        await Report().Handle(new("S1", [input with { InstalledOnBuild = null }]), CancellationToken.None);
        Assert.Null(Assert.Single(_stored).InstalledOnBuild);
        Assert.Equal(accepted ? build : null, Assert.Single(_removed).InstalledOnBuild);
        Assert.Empty(_raised);
    }

    [Fact]
    public async Task TheQuery_ListsNewestFirstAndSaysWhenItWasLastSent()
    {
        var query = new GetUpdateHistoryQueryHandler(_hosts.Object, _history.Object, _failures.Object, _timeline.Object);
        Assert.Null((await query.Handle(new GetUpdateHistoryQuery(_host.Id), CancellationToken.None)).LastReportedUtc);

        await Report().Handle(new ReportUpdateHistoryCommand("S1", [
            new(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), null, "Older", "INSTALL", "SUCCEEDED", null),
            new(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), null, "Newer", "UNINSTALL", "ABORTED", null)]), CancellationToken.None);

        var dto = await query.Handle(new GetUpdateHistoryQuery(_host.Id), CancellationToken.None);
        Assert.Equal(["Newer", "Older"], dto.Entries.Select(e => e.Title));
        Assert.Equal("Uninstall", dto.Entries[0].Operation);
        Assert.Equal("Aborted", dto.Entries[0].Result);
        Assert.NotNull(dto.LastReportedUtc);
    }

    [Theory]
    [InlineData("NOPE", "SUCCEEDED", null, Id)]
    [InlineData("INSTALL", "DONE", null, Id)]
    [InlineData("INSTALL", "FAILED", "failed", Id)]
    [InlineData("INSTALL", "FAILED", "0x80070070", "not-a-guid")]
    public void TheValidator_RefusesWordsItDoesNotKnow(string operation, string result, string? code, string id)
    {
        var command = new ReportUpdateHistoryCommand("S1", [new(DateTimeOffset.UtcNow, id, "KB1", operation, result, code)]);

        Assert.False(new ReportUpdateHistoryCommandValidator().Validate(command).IsValid);
    }

    [Fact]
    public void TheValidator_AcceptsAFailureWithACodeAndAnEntryWithNoUpdateId()
    {
        var command = new ReportUpdateHistoryCommand("S1", [Entry("KB1", "FAILED", "0x80070070"), Entry("KB2", id: null)]);

        Assert.True(new ReportUpdateHistoryCommandValidator().Validate(command).IsValid);
    }

    private static UpdateHistoryInput Ago(int days, string title, string result, string? code = null, string operation = "INSTALL") =>
        new(DateTimeOffset.UtcNow.AddDays(-days), null, title, operation, result, code);

    private ReportPatchFailureCommand? _filed;

    private async Task ReportAsync(params UpdateHistoryInput[] entries)
    {
        _sender.Setup(s => s.Send(It.IsAny<ReportPatchFailureCommand>(), It.IsAny<CancellationToken>()))
            .Callback<MediatR.IRequest<MediatR.Unit>, CancellationToken>((c, _) => _filed = (ReportPatchFailureCommand)c)
            .ReturnsAsync(MediatR.Unit.Value);
        await Report().Handle(new ReportUpdateHistoryCommand("S1", entries), CancellationToken.None);
    }

    [Theory]
    [InlineData("FAILED", "failed to install")]
    [InlineData("SUCCEEDED_WITH_ERRORS", "installed with errors")]
    public async Task ANewestInstallThatFailedOrFinishedWithErrors_IsFiledAsAWindowsFailureAndRetriedOnce(string result, string words)
    {
        await ReportAsync(Ago(1, "KB5132061", result, Retryable));

        Assert.NotNull(_filed);
        Assert.Equal("Windows", _filed!.ApplicationName);
        Assert.StartsWith(UpdateHistoryFailureSync.Marker, _filed.Details);
        Assert.Contains(words, _filed.Details);
        Assert.Contains(Retryable, _filed.Details);
        Assert.Single(_raised);
        _events.Verify(e => e.PatchNowRequestedAsync(_host.Id, "Windows", UpdateHistoryFailureSync.Requester, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ALaterSuccessfulInstall_ClosesTheFailureItFiled_AndRetriesNothing()
    {
        _outstanding.Add(PatchFailure.Open(_host.Id, "Windows", null, null, null, "Windows Update history: KB1 failed to install.", DateTimeOffset.UtcNow.AddDays(-3)));

        await ReportAsync(Ago(1, "KB2", "SUCCEEDED"), Ago(3, "KB1", "FAILED", "0x80070070"));

        Assert.Equal(PatchFailureResolution.PatchSucceeded, _outstanding[0].Resolution);
        Assert.Null(_filed);
        Assert.Empty(_raised);
    }

    [Fact]
    public async Task WhenNothingIsWaiting_NothingIsFiledOrRetried_AndTheFailureItFiledCloses()
    {
        _host.RecordOperatingSystemPatched();
        _outstanding.Add(PatchFailure.Open(_host.Id, "Windows", null, null, null, "Windows Update history: KB1 failed to install.", DateTimeOffset.UtcNow.AddDays(-1)));

        await ReportAsync(Ago(1, "KB1", "FAILED", "0x80070070"));

        Assert.Equal(PatchFailureResolution.PatchSucceeded, _outstanding[0].Resolution);
        Assert.Null(_filed);
        Assert.Empty(_raised);
    }

    [Fact]
    public async Task AFailureTheAgentFiledItselfIsLeftAlone()
    {
        _outstanding.Add(PatchFailure.Open(_host.Id, "Windows", null, null, null, "exit 1: the agent's own output", DateTimeOffset.UtcNow.AddDays(-2)));

        await ReportAsync(Ago(1, "KB1", "FAILED", "0x80070070"));

        Assert.Null(_filed);
        Assert.Empty(_raised);
        Assert.Equal("exit 1: the agent's own output", _outstanding[0].Details);
    }

    [Fact]
    public async Task AnOldFailure_IsNotFiled()
    {
        await ReportAsync(Ago(20, "KB1", "FAILED", "0x80070070"));

        Assert.Null(_filed);
        Assert.Empty(_raised);
    }

    [Fact]
    public async Task AHostInMaintenance_GetsTheFailureButNoRetry()
    {
        _host.StartMaintenance(DateTimeOffset.UtcNow, null, "working on it");

        await ReportAsync(Ago(1, "KB1", "FAILED", Retryable));

        Assert.NotNull(_filed);
        Assert.Empty(_raised);
    }

    [Fact]
    public async Task AServer_GetsTheFailureButNoRetry()
    {
        _host.RecordRole(true);

        await ReportAsync(Ago(1, "KB1", "FAILED", Retryable));

        Assert.NotNull(_filed);
        Assert.Empty(_raised);
    }

    [Fact]
    public async Task ARetryStillLive_IsNotSentTwice()
    {
        _live.Add(ForcedPatchRun.Request(_host.Id, "Windows", "Windows", DateTimeOffset.UtcNow, ForcedPatchRun.DefaultLifetime));

        await ReportAsync(Ago(1, "KB1", "FAILED", Retryable));

        Assert.Empty(_raised);
    }

    [Fact]
    public async Task ACancelledOrUninstalledEntry_IsNotAFailure()
    {
        await ReportAsync(Ago(1, "KB1", "ABORTED"), Ago(2, "KB2", "FAILED", "0x80070070", "UNINSTALL"));

        Assert.Null(_filed);
        Assert.Empty(_raised);
    }

    [Fact]
    public async Task TheQuery_ExplainsAFailedInstallAndSaysWhenKintsugiIsRetrying()
    {
        await ReportAsync(Ago(1, "KB1", "FAILED", Retryable), Ago(2, "KB0", "SUCCEEDED"));
        _outstanding.Add(PatchFailure.Open(_host.Id, "Windows", null, null, null, "Windows Update history: KB1 failed to install.", DateTimeOffset.UtcNow));

        var dto = await new GetUpdateHistoryQueryHandler(_hosts.Object, _history.Object, _failures.Object, _timeline.Object)
            .Handle(new GetUpdateHistoryQuery(_host.Id), CancellationToken.None);

        Assert.True(dto.Retrying);
        Assert.False(string.IsNullOrEmpty(dto.Entries[0].Explanation));
        Assert.False(string.IsNullOrEmpty(dto.Entries[0].SuggestedFix));
        Assert.Null(dto.Entries[1].Explanation);
    }

    private PatchFailure OpenOurs(int firstFailedDaysAgo = 10) =>
        PatchFailure.Open(_host.Id, "Windows", null, null, null, "Windows Update history: KB1 failed to install.", DateTimeOffset.UtcNow.AddDays(-firstFailedDaysAgo));

    private void Tried(params double[] hoursAgo)
    {
        foreach (var h in hoursAgo)
        {
            _tries.Add(HostEvent.Record(_host.Id, HostEventKind.PatchNowRequested, "Windows", DateTimeOffset.UtcNow.AddHours(-h), actor: UpdateHistoryFailureSync.Requester));
        }
    }

    [Theory]
    [InlineData(new double[0], true)]
    [InlineData(new[] { 12.0 }, false)]
    [InlineData(new[] { 25.0 }, true)]
    [InlineData(new[] { 100.0, 48.0 }, false)]
    [InlineData(new[] { 200.0, 80.0 }, true)]
    [InlineData(new[] { 300.0, 200.0, 80.0 }, false)]
    public async Task TheRetriesAreSpacedOutAndStopAtThree(double[] triesHoursAgo, bool retried)
    {
        _outstanding.Add(OpenOurs(20));
        Tried(triesHoursAgo);

        await ReportAsync(Ago(1, "KB1", "FAILED", Retryable));

        Assert.Equal(retried ? 1 : 0, _raised.Count);
    }

    [Theory]
    [InlineData("0x80070070")]
    [InlineData("0x800f0922")]
    public async Task ACauseARetryCannotFix_IsFiledButNotRetried(string code)
    {
        await ReportAsync(Ago(1, "KB1", "FAILED", code));

        Assert.NotNull(_filed);
        Assert.Empty(_raised);
    }

    [Fact]
    public async Task TheQuery_SaysHowManyTriesAreUsedAndWhenTheNextIs_AndWhenItStopped()
    {
        _outstanding.Add(OpenOurs());
        Tried(30.0);
        var query = new GetUpdateHistoryQueryHandler(_hosts.Object, _history.Object, _failures.Object, _timeline.Object);

        var one = await query.Handle(new GetUpdateHistoryQuery(_host.Id), CancellationToken.None);
        Assert.Equal(1, one.RetriesUsed);
        Assert.Equal(3, one.MaxRetries);
        Assert.False(one.RetryStopped);
        Assert.NotNull(one.NextRetryUtc);

        Tried(20.0, 5.0);
        var done = await query.Handle(new GetUpdateHistoryQuery(_host.Id), CancellationToken.None);
        Assert.True(done.RetryStopped);
        Assert.Null(done.NextRetryUtc);
    }

    [Fact]
    public async Task TheSameFailureAgain_IsNotFiledAgain_SoARepeatingFailureAddsNoNoise()
    {
        _outstanding.Add(PatchFailure.Open(_host.Id, "Windows", null, null, null, UpdateHistoryFailureSync.Describe(
            HostUpdateHistoryEntry.Create(_host.Id, DateTimeOffset.UtcNow.AddDays(-2), null, "KB1", UpdateHistoryOperation.Install, UpdateHistoryResult.Failed, Retryable)),
            DateTimeOffset.UtcNow.AddDays(-2)));

        await ReportAsync(Ago(1, "KB1", "FAILED", Retryable));

        Assert.Null(_filed);
    }

    [Fact]
    public async Task ARowTheAgentHasSinceRewritten_IsNeverWrittenOver_AfterKintsugiRetriedIt()
    {
        _outstanding.Add(PatchFailure.Open(_host.Id, "Windows", null, null, null, "exit 1: the agent's real output", DateTimeOffset.UtcNow.AddDays(-5)));
        Tried(60.0);

        await ReportAsync(Ago(1, "KB1", "FAILED", Retryable));

        Assert.Null(_filed);
        Assert.Equal("exit 1: the agent's real output", _outstanding[0].Details);
    }
}
