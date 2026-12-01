using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.RestartPolicy.Commands.ReportRestart;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Application;

public class RestartReportTests
{
    private static readonly DateTimeOffset Required = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private static ReportRestartCommand Command(DateTimeOffset? deadline = null, int snoozes = 1) =>
        new("S1", Required, deadline ?? Required.AddDays(3), RestartMethod.User, snoozes, ExtensionUsed: true, CallGraceUsed: false);

    private static (ReportRestartCommandHandler Handler, Mock<IRestartReportRepository> Reports, Mock<IUnitOfWork> Uow, Host Host) Arrange(bool alreadyReported = false)
    {
        var host = new Host("h", "S1", "Windows 11");
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(host);
        var reports = new Mock<IRestartReportRepository>();
        reports.Setup(r => r.ExistsAsync(host.Id, Required, It.IsAny<CancellationToken>())).ReturnsAsync(alreadyReported);
        var uow = new Mock<IUnitOfWork>();
        return (new ReportRestartCommandHandler(hosts.Object, reports.Object, uow.Object), reports, uow, host);
    }

    [Fact]
    public async Task ANewCycle_IsRecordedWithWhatTheAgentSaid()
    {
        var (handler, reports, uow, host) = Arrange();

        var recorded = await handler.Handle(Command(), CancellationToken.None);

        Assert.True(recorded);
        reports.Verify(r => r.AddAsync(It.Is<RestartReport>(x =>
            x.HostId == host.Id && x.RequiredAtUtc == Required && x.DeadlineAtUtc == Required.AddDays(3) &&
            x.Method == RestartMethod.User && x.SnoozesUsed == 1 && x.ExtensionUsed && !x.CallGraceUsed), It.IsAny<CancellationToken>()), Times.Once);
        uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>A retry after a lost answer must add nothing.</summary>
    [Fact]
    public async Task TheSameCycleReportedAgain_AddsNothing()
    {
        var (handler, reports, uow, _) = Arrange(alreadyReported: true);

        var recorded = await handler.Handle(Command(), CancellationToken.None);

        Assert.False(recorded);
        reports.Verify(r => r.AddAsync(It.IsAny<RestartReport>(), It.IsAny<CancellationToken>()), Times.Never);
        uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUnknownHost_IsNotFound()
    {
        var hosts = new Mock<IHostRepository>();
        var handler = new ReportRestartCommandHandler(hosts.Object, Mock.Of<IRestartReportRepository>(), Mock.Of<IUnitOfWork>());

        await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(Command(), CancellationToken.None));
    }

    [Fact]
    public void ADeadlineBeforeTheRestartWasNeeded_IsRefused()
    {
        Assert.Throws<DomainException>(() => RestartReport.Record(Guid.NewGuid(), Required, Required.AddHours(-1), RestartMethod.Forced, 0, false, false));
    }

    [Fact]
    public void TheValidator_AcceptsAGoodReportAndRefusesBadOnes()
    {
        var validator = new ReportRestartCommandValidator();

        Assert.True(validator.Validate(Command()).IsValid);
        Assert.False(validator.Validate(Command(deadline: Required.AddHours(-1))).IsValid);
        Assert.False(validator.Validate(Command(snoozes: -1)).IsValid);
        Assert.False(validator.Validate(Command() with { RequiredAtUtc = DateTimeOffset.UtcNow.AddDays(1), DeadlineAtUtc = DateTimeOffset.UtcNow.AddDays(2) }).IsValid);
        Assert.False(validator.Validate(Command() with { Method = (RestartMethod)99 }).IsValid);
    }
}
