using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpdateHistory.Commands.ReportUpdateHistory;
using Kintsugi.Application.UpdateHistory.Queries.GetUpdateHistory;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application;

public class UpdateHistoryTests
{
    private const string Id = "0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a";

    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<IHostUpdateHistoryRepository> _history = new();
    private readonly Mock<IUnitOfWork> _unit = new();
    private readonly List<HostUpdateHistoryEntry> _stored = [];
    private readonly List<HostUpdateHistoryEntry> _removed = [];
    private readonly Host _host = new("pc", "S1", "Windows 11");

    public UpdateHistoryTests()
    {
        _hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _hosts.Setup(r => r.GetByIdAsync(_host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _history.Setup(r => r.GetForHostAsync(_host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(() => _stored.ToList());
        _history.Setup(r => r.AddAsync(It.IsAny<HostUpdateHistoryEntry>(), It.IsAny<CancellationToken>()))
            .Callback<HostUpdateHistoryEntry, CancellationToken>((e, _) => _stored.Add(e)).Returns(Task.CompletedTask);
        _history.Setup(r => r.Remove(It.IsAny<HostUpdateHistoryEntry>())).Callback<HostUpdateHistoryEntry>(e => { _removed.Add(e); _stored.Remove(e); });
    }

    private ReportUpdateHistoryCommandHandler Report() => new(_hosts.Object, _history.Object, _unit.Object);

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

    [Fact]
    public async Task TheQuery_ListsNewestFirstAndSaysWhenItWasLastSent()
    {
        var query = new GetUpdateHistoryQueryHandler(_hosts.Object, _history.Object);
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
}
