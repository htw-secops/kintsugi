using System.Text.Json;
using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Application.Hosts.Commands.ServerPatching;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Application.Hosts;

/// <summary>IP-1130: the admin commands that set a server's patch mode and press Do now, and the check-in that answers it.</summary>
public class ServerPatchingCommandTests
{
    private const string Admin = "admin@example.com";

    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<IHostEventRecorder> _events = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Host _server = new("srv-1", "SERIAL-1", "Windows Server 2022");
    private readonly Host _laptop = new("pc-1", "SERIAL-2", "Windows 11");

    public ServerPatchingCommandTests()
    {
        _server.RecordRole(isServer: true);
        _hosts.Setup(r => r.GetByIdAsync(_server.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_server);
        _hosts.Setup(r => r.GetByIdAsync(_laptop.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_laptop);
    }

    private SetServerPatchModeCommandHandler SetMode() => new(_hosts.Object, _events.Object, _unitOfWork.Object);
    private RequestServerPatchRunCommandHandler DoNow() => new(_hosts.Object, _events.Object, _unitOfWork.Object);

    private static readonly ServerPatchWindowDto SundayNight = new("Sunday", "22:00", 2, "Australia/Sydney");

    [Fact]
    public async Task SettingWindowMode_SavesTheWindow_AndRecordsWhoDidIt()
    {
        await SetMode().Handle(new SetServerPatchModeCommand(_server.Id, ServerPatchMode.Window, SundayNight, Admin), CancellationToken.None);

        Assert.Equal(ServerPatchMode.Window, _server.PatchMode);
        Assert.Equal(new ServerPatchWindow(DayOfWeek.Sunday, new TimeOnly(22, 0), 2, "Australia/Sydney"), _server.PatchWindow);
        _events.Verify(e => e.HostProfileChangedAsync(
            _server.Id, Admin, "patch mode set to maintenance window: Sunday 22:00 for 2 h (Australia/Sydney)",
            It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SavingTheSameMode_LeavesNoEvent()
    {
        await SetMode().Handle(new SetServerPatchModeCommand(_server.Id, ServerPatchMode.Manual, null, Admin), CancellationToken.None);

        _events.VerifyNoOtherCalls();
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnEndUserDevice_IsRefused_AndNothingIsSaved()
    {
        await Assert.ThrowsAsync<DomainException>(() =>
            SetMode().Handle(new SetServerPatchModeCommand(_laptop.Id, ServerPatchMode.Anytime, null, Admin), CancellationToken.None));
        await Assert.ThrowsAsync<DomainException>(() =>
            DoNow().Handle(new RequestServerPatchRunCommand(_laptop.Id, Admin), CancellationToken.None));

        _events.VerifyNoOtherCalls();
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUnknownHost_IsNotFound()
    {
        await Assert.ThrowsAsync<NotFoundException>(() =>
            DoNow().Handle(new RequestServerPatchRunCommand(Guid.NewGuid(), Admin), CancellationToken.None));
    }

    [Fact]
    public async Task DoNow_RecordsItsOwnEvent_AndIsPending()
    {
        await DoNow().Handle(new RequestServerPatchRunCommand(_server.Id, Admin), CancellationToken.None);

        Assert.True(_server.PatchRunPending);
        _events.Verify(e => e.ServerPatchRunRequestedAsync(
            _server.Id, Admin, "patches at its next check-in (manual mode)", It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DoNow_InAnytimeMode_IsRefused()
    {
        _server.SetPatchMode(ServerPatchMode.Anytime, null);

        await Assert.ThrowsAsync<DomainException>(() =>
            DoNow().Handle(new RequestServerPatchRunCommand(_server.Id, Admin), CancellationToken.None));
        _events.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("Sunday", "22:00", 2, "Australia/Sydney", true)]
    [InlineData("sunday", "22:00", 2, "Australia/Sydney", true)]
    [InlineData("0", "22:00", 2, "Australia/Sydney", false)]       // a day by name only
    [InlineData("Funday", "22:00", 2, "Australia/Sydney", false)]
    [InlineData("Sunday", "10pm", 2, "Australia/Sydney", false)]
    [InlineData("Sunday", "22:00", 0, "Australia/Sydney", false)]   // at least an hour
    [InlineData("Sunday", "22:00", 25, "Australia/Sydney", false)]
    [InlineData("Sunday", "22:00", 2, "", false)]
    public void TheValidator_ReadsTheWindowStrictly(string day, string start, int hours, string zone, bool valid)
    {
        var result = new SetServerPatchModeCommandValidator().Validate(
            new SetServerPatchModeCommand(_server.Id, ServerPatchMode.Window, new ServerPatchWindowDto(day, start, hours, zone), Admin));

        Assert.Equal(valid, result.IsValid);
    }

    [Fact]
    public void TheValidator_WantsAWindowForWindowModeOnly()
    {
        var validator = new SetServerPatchModeCommandValidator();

        Assert.False(validator.Validate(new SetServerPatchModeCommand(_server.Id, ServerPatchMode.Window, null, Admin)).IsValid);
        Assert.True(validator.Validate(new SetServerPatchModeCommand(_server.Id, ServerPatchMode.Manual, null, Admin)).IsValid);
        Assert.False(validator.Validate(new SetServerPatchModeCommand(_server.Id, (ServerPatchMode)7, null, Admin)).IsValid);
    }

    /// <summary>The agents will send `serverRunFinishedUtc` on RegisterHostRequest (IP-1131); it binds the way the API reads bodies.</summary>
    [Fact]
    public void TheAgentsRunFinishTime_BindsIntoTheCheckIn()
    {
        var command = JsonSerializer.Deserialize<CreateHostCommand>(
            """{"hostname":"h","serialNumber":"S1","serverRunFinishedUtc":"2026-12-10T03:00:00Z"}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(new DateTimeOffset(2026, 12, 10, 3, 0, 0, TimeSpan.Zero), command!.ServerRunFinishedUtc);
    }

    private CreateHostCommandHandler CheckIn(Host existing)
    {
        _hosts.Setup(r => r.GetBySerialNumberAsync(existing.SerialNumber, It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        return new CreateHostCommandHandler(
            _hosts.Object, _unitOfWork.Object, Mock.Of<ICheckInLoadBalancer>(), Mock.Of<IPatchFailureRepository>(),
            Mock.Of<IRestartPolicyRepository>(), CheckInDoubles.Baselines(), Mock.Of<ILocationSettingsRepository>());
    }

    [Fact]
    public async Task TheCheckIn_TellsAServerToPatch_WhenDoNowIsPending_AndClearsItOnceARunFinishedAfterIt()
    {
        _server.RequestPatchRun(DateTimeOffset.UtcNow.AddMinutes(-30));
        var handler = CheckIn(_server);

        var first = await handler.Handle(new CreateHostCommand("srv-1", "SERIAL-1"), CancellationToken.None);
        Assert.Equal(new ServerPatchingDto(ServerPatchMode.Manual, PatchNow: true), first.ServerPatching);

        // The next check-in reports the run, so the same answer already says no.
        var second = await handler.Handle(
            new CreateHostCommand("srv-1", "SERIAL-1", ServerRunFinishedUtc: DateTimeOffset.UtcNow.AddMinutes(-1)), CancellationToken.None);
        Assert.Equal(new ServerPatchingDto(ServerPatchMode.Manual, PatchNow: false), second.ServerPatching);
        Assert.False(_server.PatchRunPending);
        Assert.NotNull(_server.LastServerRunFinishedUtc);
        // Stored, but not sent back: the agent's answer carries no patch-mode fields under `host` (CheckInAnswerShapeTests).
        Assert.Null(second.Host.LastServerRunFinishedUtc);
    }

    [Fact]
    public async Task TheCheckIn_SaysAnytime_AndMaintenanceHoldsIt()
    {
        _server.SetPatchMode(ServerPatchMode.Anytime, null);
        var handler = CheckIn(_server);

        Assert.True((await handler.Handle(new CreateHostCommand("srv-1", "SERIAL-1"), CancellationToken.None)).ServerPatching!.PatchNow);

        _server.StartMaintenance(DateTimeOffset.UtcNow, until: null, reason: null);
        var held = await handler.Handle(new CreateHostCommand("srv-1", "SERIAL-1"), CancellationToken.None);
        Assert.Equal(new ServerPatchingDto(ServerPatchMode.Anytime, PatchNow: false), held.ServerPatching);
    }

    [Fact]
    public async Task AnEndUserDevice_GetsNoServerPatchingAnswer()
    {
        var result = await CheckIn(_laptop).Handle(new CreateHostCommand("pc-1", "SERIAL-2"), CancellationToken.None);

        Assert.Null(result.ServerPatching);
    }

    [Fact]
    public async Task ANewlyEnrolledServer_IsManual_AndToldNotNow()
    {
        var handler = new CreateHostCommandHandler(
            _hosts.Object, _unitOfWork.Object, Mock.Of<ICheckInLoadBalancer>(), Mock.Of<IPatchFailureRepository>(),
            Mock.Of<IRestartPolicyRepository>(), CheckInDoubles.Baselines(), Mock.Of<ILocationSettingsRepository>());

        var result = await handler.Handle(new CreateHostCommand("srv-2", "SERIAL-3", IsServer: true), CancellationToken.None);

        Assert.Equal(new ServerPatchingDto(ServerPatchMode.Manual, PatchNow: false), result.ServerPatching);
    }
}
