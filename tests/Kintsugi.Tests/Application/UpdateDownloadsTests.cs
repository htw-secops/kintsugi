using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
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
    private readonly Mock<IUnitOfWork> _unit = new();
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
    }

    private ReportUpdateDownloadsCommandHandler Handler() => new(_hosts.Object, _downloads.Object, _unit.Object);

    private static UpdateDownloadInput Ready(string id) => new(id, "2026-11 Security Update (KB5132061)", "READY", null);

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
