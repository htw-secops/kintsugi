using MediatR;
using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts.Commands.RemoveHostBySerial;
using Kintsugi.Application.Hosts.Commands.RequestHostRemoval;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application.Hosts;

/// <summary>IP-1257: removing a host by serial for GW Tools' decommission. The four answers, and that the removal itself is
/// the Hosts screen's own command, sent through MediatR rather than written a second time.</summary>
public class RemoveHostBySerialTests
{
    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<IBitLockerKeyRepository> _keys = new();
    private readonly Mock<ILapsRepository> _laps = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<ISender> _sender = new();

    public RemoveHostBySerialTests()
    {
        // The real removal handler behind the mocked sender, so "removal_requested" is seen to soft-delete the row.
        _sender.Setup(s => s.Send(It.IsAny<RequestHostRemovalCommand>(), It.IsAny<CancellationToken>()))
            .Returns((RequestHostRemovalCommand c, CancellationToken t) =>
                new RequestHostRemovalCommandHandler(_hosts.Object, _keys.Object, _laps.Object, _unitOfWork.Object).Handle(c, t));
    }

    private RemoveHostBySerialCommandHandler Handler() => new(_hosts.Object, _sender.Object);

    private Host Existing(string serial = "5CG4123ABC", bool server = false)
    {
        var host = new Host("PC-1", serial);
        if (server)
        {
            host.RecordRole(true);
        }

        _hosts.Setup(r => r.GetBySerialNumberIncludingRemovedAsync("5CG4123ABC", It.IsAny<CancellationToken>())).ReturnsAsync(host);
        _hosts.Setup(r => r.GetByIdAsync(host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(host);
        return host;
    }

    [Fact]
    public async Task ALiveEndUserDevice_HasItsRemovalRequested_ThroughTheExistingCommand()
    {
        var host = Existing();

        var outcome = await Handler().Handle(new RemoveHostBySerialCommand("  5cg4123abc "), CancellationToken.None);

        Assert.Equal(new HostRemovalResponse("5CG4123ABC", "removal_requested"), outcome.ToResponse());
        Assert.Equal(host.Id, outcome.HostId);
        _sender.Verify(s => s.Send(It.Is<RequestHostRemovalCommand>(c => c.Id == host.Id), It.IsAny<CancellationToken>()), Times.Once);
        Assert.NotNull(host.DeletedAtUtc);
        Assert.True(host.RemovalRequested);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ASecondCall_OnTheSameSerial_IsAlreadyRemoved_AndChangesNothing()
    {
        var host = Existing();
        await Handler().Handle(new RemoveHostBySerialCommand("5CG4123ABC"), CancellationToken.None);
        var removedAt = host.DeletedAtUtc;

        var again = await Handler().Handle(new RemoveHostBySerialCommand("5cg4123abc"), CancellationToken.None);

        Assert.Equal("already_removed", again.Result);
        Assert.Equal(removedAt, host.DeletedAtUtc);
        _sender.Verify(s => s.Send(It.IsAny<RequestHostRemovalCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NoRow_IsNotFound_AndChangesNothing()
    {
        _hosts.Setup(r => r.GetBySerialNumberIncludingRemovedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((Host?)null);

        var outcome = await Handler().Handle(new RemoveHostBySerialCommand("nope"), CancellationToken.None);

        Assert.Equal(new HostRemovalResponse("NOPE", "not_found"), outcome.ToResponse());
        Assert.Null(outcome.HostId);
        _sender.Verify(s => s.Send(It.IsAny<RequestHostRemovalCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AServer_IsRefused_AndNothingChanges()
    {
        var host = Existing(server: true);

        var outcome = await Handler().Handle(new RemoveHostBySerialCommand("5CG4123ABC"), CancellationToken.None);

        Assert.Equal("server_refused", outcome.Result);
        Assert.Null(host.DeletedAtUtc);
        Assert.False(host.RemovalRequested);
        _sender.Verify(s => s.Send(It.IsAny<RequestHostRemovalCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnEmptySerial_IsInvalid(string? serial)
    {
        Assert.False(new RemoveHostBySerialCommandValidator().Validate(new RemoveHostBySerialCommand(serial)).IsValid);
    }

    [Fact]
    public void ASerialOverTheCap_IsInvalid_AndOneAtTheCapIsNot()
    {
        var validator = new RemoveHostBySerialCommandValidator();

        Assert.True(validator.Validate(new RemoveHostBySerialCommand(new string('A', 100))).IsValid);
        Assert.True(validator.Validate(new RemoveHostBySerialCommand(" " + new string('A', 100) + " ")).IsValid);
        Assert.False(validator.Validate(new RemoveHostBySerialCommand(new string('A', 101))).IsValid);
    }
}
