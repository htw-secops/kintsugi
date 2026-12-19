using System.Text.Json;
using Moq;
using Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;
using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Autonomy.Commands.RecordKevBacklogSnapshot;
using Kintsugi.Application.Autonomy.Commands.RecordKevExposures;
using Kintsugi.Application.Autonomy.Queries.GetKevBacklog;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application.Autonomy;

public class KevBacklogTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset NowUtc { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => NowUtc;
    }

    private static KevDetection Finding(string? serial, string cve, DateTimeOffset detected, bool offline = false) =>
        new(Guid.NewGuid(), serial, "host", offline ? Now.AddDays(-7) : Now, cve, detected, "Application", "1.2.3",
            new DateOnly(2011, 4, 1));

    private static KevReading Reading(params KevDetection[] findings)
    {
        var stamp = new KevExposureRefresh();
        stamp.Record(Now, Now.AddMinutes(-6), findings.Length, new KevCoverage
        {
            ManagedDevices = 3, AssessedDevices = 3, OperatingSystems = 3, AssessedOperatingSystems = 3,
            CatalogueUtc = Now.AddMinutes(-6), AdvisoryUtc = Now
        });
        return new(stamp, findings);
    }

    [Fact]
    public void ElapsedTimeIsPreciseAcrossMidnightAndTheCallersUtcOffset()
    {
        var reading = Reading(
            Finding("A", "CVE-2026-1111", Now.AddHours(-48).AddTicks(-1), true),
            Finding("B", "CVE-2026-1111", Now.AddHours(-48)),
            Finding("C", "CVE-2026-2222", Now.AddHours(-24).ToOffset(TimeSpan.FromHours(11))),
            Finding("D", "CVE-2026-3333", Now.AddHours(-24).AddTicks(1)));
        Assert.Equal(new KevBacklogPoint(4, 3, 1, 2, 1, "CVE-2026-1111", 2), KevBacklog.Compute(reading, Now));
    }

    [Fact]
    public async Task FeedBacklogAndReportUseTheEarliestOpenNativeDetectionPerSerial()
    {
        var reading = Reading(
            Finding("A", "CVE-2026-1234", Now.AddHours(-1)),
            Finding("A", "CVE-2026-1234", Now.AddHours(-49)),
            Finding("A", "CVE-2026-2345", Now.AddHours(-20)),
            Finding("B", "CVE-2026-2345", Now.AddHours(-2)),
            Finding(null, "CVE-2026-3456", Now.AddDays(-90)));
        var repo = new Mock<IKevExposureRepository>();
        repo.Setup(r => r.ReadAsync(Ct)).ReturnsAsync(reading);
        var feed = await new GetIntegrationKevFindingsQueryHandler(repo.Object, new Clock()).Handle(new(), Ct);
        Assert.True(feed.SourceOk);
        Assert.Equal(4, feed.Findings.Count);
        Assert.All(feed.Findings, f => Assert.Equal("kintsugi", f.Source));
        Assert.Equal(Now.AddHours(-49), feed.Findings[0].FoundAt);
        var json = JsonSerializer.SerializeToElement(feed);
        Assert.Equal("kintsugi", json.GetProperty("source").GetString());
        Assert.Equal(Now, json.GetProperty("synced_at").GetDateTimeOffset());
        Assert.Equal(Now.AddMinutes(15), json.GetProperty("valid_until").GetDateTimeOffset());
        Assert.Equal("1.2.3", json.GetProperty("findings")[0].GetProperty("installed_version").GetString());
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        var previous = KevBacklogSnapshot.Record(Now.AddDays(-1), 8, 5, 3, 3, 0, null, 0);
        var legacy = KevBacklogSnapshot.Record(Now.AddDays(-2), 300, 40, 260, 0, 1, null, 0);
        typeof(KevBacklogSnapshot).GetProperty(nameof(KevBacklogSnapshot.Basis))!.SetValue(legacy, "previous-policy");
        snapshots.Setup(s => s.GetSinceAsync(It.IsAny<DateTimeOffset>(), Ct))
            .ReturnsAsync([legacy, previous, KevBacklogSnapshot.Record(Now, 12, 9, 3, 1, 0, null, 0)]);
        var result = await new GetKevBacklogQueryHandler(snapshots.Object, repo.Object, new Clock()).Handle(new(), Ct);
        Assert.Equal(8, Assert.Single(result.Series).DevicesOpen);
        Assert.Equal(2, result.Today!.DevicesOpen);
        Assert.Equal(new[] { 2, 1 }, result.TopDevices!.Select(d => d.ExploitedCveCount));
        Assert.Equal(feed.ValidUntil, result.ValidUntilUtc);
        Assert.Equal(1, result.Today.Overdue);
        Assert.Equal("CVE-2026-2345", result.Today.TopCveId);
        Assert.Equal(0, result.Today.DueWithin24Hours);
        Assert.Contains("48 hours", result.Target);
        var report = ExposureReport.Build(Now, reading, new Dictionary<string, Vulnerability>(), []);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.Equal("kintsugi-detection-48h-v1", JsonSerializer.SerializeToElement(result, web).GetProperty("basis").GetString());
        Assert.Equal(result.Basis, JsonSerializer.SerializeToElement(report, web).GetProperty("basis").GetString());
        Assert.Equal(result.Today.Overdue, report.DevicesPastTarget);
        Assert.Equal(result.Today.DevicesOpen, report.DevicesOpen);
        Assert.Equal(3, report.DeviceCvePairs);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("future")]
    [InlineData("torn")]
    [InlineData("missing")]
    [InlineData("expired-catalogue")]
    public async Task UnhealthyRecordsAreNeverACleanDay(string reason)
    {
        var reading = Reading();
        if (reason == "stale") reading.Refresh.Record(Now.AddMinutes(-16), Now.AddHours(-1), 0);
        if (reason == "future") reading.Refresh.Record(Now.AddSeconds(1), Now, 0);
        if (reason == "torn") reading.Refresh.Record(Now, Now, 1);
        if (reason == "expired-catalogue") reading.Refresh.Record(Now, Now.AddHours(-4), 0);
        var repo = new Mock<IKevExposureRepository>();
        repo.Setup(r => r.ReadAsync(Ct)).ReturnsAsync(reason == "missing" ? null : reading);
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        snapshots.Setup(s => s.GetSinceAsync(It.IsAny<DateTimeOffset>(), Ct)).ReturnsAsync([]);
        var feed = await new GetIntegrationKevFindingsQueryHandler(repo.Object, new Clock()).Handle(new(), Ct);
        Assert.False(feed.SourceOk);
        Assert.Empty(feed.Findings);
        var backlog = await new GetKevBacklogQueryHandler(snapshots.Object, repo.Object, new Clock()).Handle(new(), Ct);
        Assert.Null(backlog.Today);
        Assert.Null(backlog.TopDevices);
        Assert.Null(backlog.ValidUntilUtc);
        var save = new RecordKevBacklogSnapshotCommandHandler(snapshots.Object, repo.Object, Mock.Of<IUnitOfWork>(), new Clock());
        Assert.False(await save.Handle(new(), Ct));
        snapshots.Verify(r => r.AddAsync(It.IsAny<KevBacklogSnapshot>(), Ct), Times.Never);
    }

    [Fact]
    public async Task AZeroExpiringDuringTheReadCannotBeSaved()
    {
        var clock = new Clock();
        var reading = Reading();
        var repo = new Mock<IKevExposureRepository>();
        repo.Setup(r => r.ReadAsync(Ct)).Callback(() => clock.NowUtc = reading.Refresh.ValidUntilUtc)
            .ReturnsAsync(reading);
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        var unit = new Mock<IUnitOfWork>();
        var save = new RecordKevBacklogSnapshotCommandHandler(snapshots.Object, repo.Object, unit.Object, clock);
        Assert.False(await save.Handle(new(), Ct));
        snapshots.Verify(s => s.AddAsync(It.IsAny<KevBacklogSnapshot>(), Ct), Times.Never);
        unit.Verify(u => u.SaveChangesAsync(Ct), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadAcrossMidnightChecksTheNewDayAndUsesTheCompletedReadTime(bool alreadyRecorded)
    {
        var midnight = new DateTimeOffset(Now.UtcDateTime.Date, TimeSpan.Zero).AddDays(1);
        var clock = new Clock { NowUtc = midnight.AddSeconds(-1) };
        var reading = Reading(Finding("A", "CVE-2026-1111", midnight.AddHours(-48)));
        reading.Refresh.Record(clock.NowUtc, clock.NowUtc, 1, reading.Refresh.Coverage);
        var repo = new Mock<IKevExposureRepository>();
        repo.Setup(r => r.ReadAsync(Ct)).Callback(() => clock.NowUtc = midnight.AddSeconds(1)).ReturnsAsync(reading);
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        snapshots.Setup(s => s.ExistsForDateAsync(midnight.AddSeconds(1), Ct)).ReturnsAsync(alreadyRecorded);
        var save = new RecordKevBacklogSnapshotCommandHandler(snapshots.Object, repo.Object, Mock.Of<IUnitOfWork>(), clock);
        Assert.Equal(!alreadyRecorded, await save.Handle(new(), Ct));
        snapshots.Verify(s => s.ExistsForDateAsync(midnight.AddSeconds(1), Ct), Times.Once);
        if (alreadyRecorded) snapshots.Verify(s => s.AddAsync(It.IsAny<KevBacklogSnapshot>(), Ct), Times.Never);
        else snapshots.Verify(s => s.AddAsync(It.Is<KevBacklogSnapshot>(p =>
            p.SnapshotDateUtc == midnight && p.DevicesOverdue == 1), Ct), Times.Once);
    }

    [Fact]
    public async Task AConcurrentDailyWriterKeepsTheWinningPoint()
    {
        var repo = new Mock<IKevExposureRepository>();
        repo.Setup(r => r.ReadAsync(Ct)).ReturnsAsync(Reading());
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        snapshots.SetupSequence(s => s.ExistsForDateAsync(Now, Ct)).ReturnsAsync(false).ReturnsAsync(true);
        var unit = new Mock<IUnitOfWork>();
        var duplicate = new InvalidOperationException("duplicate day and policy");
        unit.Setup(u => u.SaveChangesAsync(Ct)).ThrowsAsync(duplicate);
        unit.Setup(u => u.IsUniqueViolation(duplicate)).Returns(true);
        var save = new RecordKevBacklogSnapshotCommandHandler(snapshots.Object, repo.Object, unit.Object, new Clock());
        Assert.False(await save.Handle(new(), Ct));
        unit.Verify(u => u.DiscardChanges(), Times.Once);
        snapshots.Verify(s => s.ExistsForDateAsync(Now, Ct), Times.Exactly(2));
    }

    [Fact]
    public async Task SuccessfulEmptyRecordIsValidAndOnlyRecordedOnce()
    {
        var repo = new Mock<IKevExposureRepository>();
        repo.Setup(r => r.ReadAsync(Ct)).ReturnsAsync(Reading());
        var feed = await new GetIntegrationKevFindingsQueryHandler(repo.Object, new Clock()).Handle(new(), Ct);
        Assert.True(feed.SourceOk);
        Assert.Empty(feed.Findings);
        var snapshots = new Mock<IKevBacklogSnapshotRepository>();
        snapshots.SetupSequence(s => s.ExistsForDateAsync(Now, Ct)).ReturnsAsync(false).ReturnsAsync(true);
        var save = new RecordKevBacklogSnapshotCommandHandler(snapshots.Object, repo.Object, Mock.Of<IUnitOfWork>(), new Clock());
        Assert.True(await save.Handle(new(), Ct));
        Assert.False(await save.Handle(new(), Ct));
        snapshots.Verify(r => r.AddAsync(It.Is<KevBacklogSnapshot>(s =>
            s.Basis == KevBacklogSnapshot.CurrentSeries && s.DevicesOpen == 0), Ct), Times.Once);
    }

    [Theory]
    [InlineData(0, 270)]
    [InlineData(1, 1)]
    [InlineData(30, 30)]
    [InlineData(269, 269)]
    [InlineData(270, 270)]
    [InlineData(299, 270)]
    [InlineData(300, 270)]
    [InlineData(301, 271)]
    [InlineData(329, 299)]
    [InlineData(330, 300)]
    [InlineData(900, 300)]
    public void TheNextPassCannotOutliveAValidReading(int validSeconds, int dueSeconds)
    {
        var stamp = new KevExposureRefresh();
        var expires = Now.AddSeconds(validSeconds);
        stamp.Record(Now, Now, 1, new KevCoverage(), expires);
        Assert.Equal(Now.AddSeconds(dueSeconds), stamp.NextDueUtc());
        Assert.Equal(expires, stamp.ValidUntilUtc);
        Assert.False(stamp.IsCurrent(expires));
    }

    [Theory]
    [InlineData(285)]
    [InlineData(300)]
    public async Task AnExpiringCatalogueCannotPostponeItsReplacement(int replacementAt)
    {
        var expires = Now.AddMinutes(5);
        var oldCatalogue = expires - KevExposureRefresh.CatalogueMaxAge;
        var stamp = new KevExposureRefresh();
        stamp.Record(Now, oldCatalogue, 0, new KevCoverage());
        var clock = new Clock { NowUtc = expires.AddSeconds(-30) };
        var repo = new Mock<IKevExposureRepository>();
        repo.Setup(r => r.WithRefreshSnapshotAsync(
                It.IsAny<Func<KevExposureRefresh, CancellationToken, Task<DateTimeOffset?>>>(), Ct))
            .Returns((Func<KevExposureRefresh, CancellationToken, Task<DateTimeOffset?>> run, CancellationToken ct) => run(stamp, ct));
        repo.Setup(r => r.GetAllAsync(Ct)).ReturnsAsync([]);
        repo.Setup(r => r.LoadInventoryAsync(It.IsAny<DateTimeOffset>(), Ct))
            .ReturnsAsync(() => new KevInventory(clock.NowUtc < Now.AddSeconds(replacementAt)
                ? oldCatalogue : expires.AddSeconds(-20), []));
        var handler = new RecordKevExposuresCommandHandler(repo.Object, Mock.Of<IUnitOfWork>(), clock);
        for (var seconds = 270; seconds < replacementAt; seconds += 15)
        {
            clock.NowUtc = Now.AddSeconds(seconds);
            // A redundant notification here can consume the subscriber's
            // next read before the replacement catalogue is available.
            Assert.Null(await handler.Handle(new(), Ct));
            Assert.Equal(Now, stamp.SyncedAtUtc);
            Assert.Equal(expires, stamp.ValidUntilUtc);
            Assert.False(stamp.IsCurrent(expires));
        }
        clock.NowUtc = Now.AddSeconds(replacementAt);
        Assert.Equal(clock.NowUtc, await handler.Handle(new(), Ct));
        Assert.True(stamp.IsCurrent(expires));
        Assert.Equal(clock.NowUtc + KevExposureRefresh.Interval, stamp.NextDueUtc());
        Assert.Null(await handler.Handle(new(), Ct));
        repo.Verify(r => r.LoadInventoryAsync(It.IsAny<DateTimeOffset>(), Ct), Times.Exactly(replacementAt == 285 ? 2 : 3));
    }

    [Fact]
    public async Task AShortDeadlineAllowsOneEarlierRefreshWithoutChangingTheObservationClock()
    {
        var stamp = new KevExposureRefresh();
        var expires = Now.AddMinutes(5).AddMilliseconds(750);
        stamp.Record(Now, Now, 1, new KevCoverage(), expires);
        var clock = new Clock { NowUtc = expires.AddSeconds(-30).AddMilliseconds(-1) };
        var repo = new Mock<IKevExposureRepository>();
        repo.Setup(r => r.WithRefreshSnapshotAsync(
                It.IsAny<Func<KevExposureRefresh, CancellationToken, Task<DateTimeOffset?>>>(), Ct))
            .Returns((Func<KevExposureRefresh, CancellationToken, Task<DateTimeOffset?>> run, CancellationToken ct) => run(stamp, ct));
        var id = Guid.NewGuid();
        var row = HostKevExposure.Create(id, "CVE-2026-1111", Now.AddDays(-3));
        repo.Setup(r => r.GetAllAsync(Ct)).ReturnsAsync([row]);
        repo.Setup(r => r.LoadInventoryAsync(It.IsAny<DateTimeOffset>(), Ct))
            .ReturnsAsync(new KevInventory(Now, [new(id, row.Cve, "A", "1")]));
        var record = new RecordKevExposuresCommandHandler(repo.Object, Mock.Of<IUnitOfWork>(), clock);

        Assert.Null(await record.Handle(new(), Ct));
        Assert.Equal(expires, stamp.ValidUntilUtc);
        Assert.False(stamp.IsCurrent(expires));
        clock.NowUtc = expires.AddSeconds(-30);
        Assert.Equal(clock.NowUtc, await record.Handle(new(), Ct));
        Assert.Null(await record.Handle(new(), Ct));
        Assert.Equal(Now.AddDays(-3), row.FirstSeenUtc);
        Assert.Equal(clock.NowUtc, row.LastSeenUtc);
        clock.NowUtc = clock.NowUtc.AddMinutes(5).AddMilliseconds(-1);
        Assert.Null(await record.Handle(new(), Ct));
        repo.Verify(r => r.LoadInventoryAsync(It.IsAny<DateTimeOffset>(), Ct), Times.Once);
    }

    [Fact]
    public async Task OnlyConfirmedClosureResetsDetectionAndAPartialReadNeverReplacesIt()
    {
        var clock = new Clock();
        var stamp = new KevExposureRefresh();
        var held = new List<HostKevExposure>();
        var repo = new Mock<IKevExposureRepository>();
        repo.Setup(r => r.WithRefreshSnapshotAsync(
                It.IsAny<Func<KevExposureRefresh, CancellationToken, Task<DateTimeOffset?>>>(), Ct))
            .Returns((Func<KevExposureRefresh, CancellationToken, Task<DateTimeOffset?>> run, CancellationToken ct) => run(stamp, ct));
        repo.Setup(r => r.GetAllAsync(Ct)).ReturnsAsync(held);
        repo.Setup(r => r.AddAsync(It.IsAny<HostKevExposure>(), Ct)).Callback<HostKevExposure, CancellationToken>((e, _) => held.Add(e));
        repo.Setup(r => r.Remove(It.IsAny<HostKevExposure>())).Callback<HostKevExposure>(e => held.Remove(e));
        var id = Guid.NewGuid();
        var inventory = new KevInventory(Now, [new(id, "cve-2026-1111", "A", "1"), new(id, "CVE-2026-1111", "B", "1")]);
        repo.SetupSequence(r => r.LoadInventoryAsync(It.IsAny<DateTimeOffset>(), Ct))
            .ReturnsAsync(inventory).ReturnsAsync(inventory).ReturnsAsync((KevInventory?)null)
            .ReturnsAsync(new KevInventory(Now, [])).ReturnsAsync(inventory);
        var unit = new Mock<IUnitOfWork>();
        var record = new RecordKevExposuresCommandHandler(repo.Object, unit.Object, clock);
        Assert.Equal(Now, await record.Handle(new(), Ct));
        Assert.Null(await record.Handle(new(), Ct)); // second worker
        clock.NowUtc = Now.AddMinutes(5);
        Assert.Equal(clock.NowUtc, await record.Handle(new(), Ct));
        Assert.Equal(Now, Assert.Single(held).FirstSeenUtc);
        Assert.Equal(clock.NowUtc, held[0].LastSeenUtc);
        Assert.Equal("A", held[0].Product);
        clock.NowUtc = Now.AddMinutes(10);
        Assert.Null(await record.Handle(new(), Ct));
        Assert.Equal(Now.AddMinutes(5), stamp.SyncedAtUtc);
        Assert.Single(held);
        clock.NowUtc = Now.AddMinutes(15);
        Assert.Equal(clock.NowUtc, await record.Handle(new(), Ct));
        Assert.Empty(held);
        Assert.Equal(0, stamp.Findings);
        clock.NowUtc = Now.AddMinutes(20);
        await record.Handle(new(), Ct);
        Assert.Equal(clock.NowUtc, Assert.Single(held).FirstSeenUtc);
        unit.Verify(u => u.SaveChangesAsync(Ct), Times.Exactly(4));
    }
}
