using Moq;
using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Autonomy.Queries.GetMostExposedDevices;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application.Autonomy;

public class MostExposedDevicesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static KevDetection Match(string? serial, string host, string cve) =>
        new(Guid.NewGuid(), serial, host, Now.AddHours(-1), cve, Now.AddHours(-30), "App", "1.0");

    private static KevReading Reading(params KevDetection[] rows)
    {
        var marker = new KevExposureRefresh();
        marker.Record(Now, Now, rows.Length, new KevCoverage
        {
            ManagedDevices = 3, AssessedDevices = 3, OperatingSystems = 3, AssessedOperatingSystems = 3,
            CatalogueUtc = Now.AddMinutes(-6), AdvisoryUtc = Now
        });
        return new(marker, rows);
    }

    private static Task<MostExposedDevicesDto?> Query(KevReading? reading, int take)
    {
        var repo = new Mock<IKevExposureRepository>();
        repo.Setup(r => r.ReadAsync(CancellationToken.None)).ReturnsAsync(reading);
        return new GetMostExposedDevicesQueryHandler(repo.Object, new Clock()).Handle(new(take), CancellationToken.None);
    }

    [Fact]
    public async Task TopRanksManagedSerialsByDistinctCveAndLinksToTheLatestHost()
    {
        var current = Match("B", "b", "CVE-1") with { LastSeenUtc = Now };
        var reading = Reading(
            Match("A", "a", "CVE-1"),
            Match("B", "old", "CVE-1") with { FoundAt = Now.AddDays(-4) }, current,
            Match("B", "b", "CVE-2"), Match("B", "b", "CVE-3"),
            Match("C", "c", "CVE-1"), Match("C", "c", "CVE-2"),
            Match(null, "missing", "CVE-1"), Match(" ", "blank", "CVE-1"));

        var result = Assert.IsType<MostExposedDevicesDto>(await Query(reading, 2));
        Assert.Equal(new[] { "b", "c" }, result.Devices.Select(d => d.Hostname));
        Assert.Equal(current.HostId, result.Devices[0].HostId);
        Assert.Equal(3, result.Devices[0].ExploitedCveCount);
        Assert.Equal(3, result.TotalDevices);
        Assert.Equal(KevBacklog.Compute(reading, Now).DevicesOpen, result.TotalDevices);
        Assert.Equal(KevBacklogSnapshot.NativeBasis, result.Basis);
        Assert.Equal(reading.Refresh.ValidUntilUtc, result.ValidUntilUtc);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public async Task AnInvalidLimitReturnsFiveAndKeepsTheTotal(int take)
    {
        var rows = Enumerable.Range(0, 7).Select(i => Match($"S-{i}", $"host-{i}", "CVE-1")).ToArray();
        var result = Assert.IsType<MostExposedDevicesDto>(await Query(Reading(rows), take));
        Assert.Equal(5, result.Devices.Count);
        Assert.Equal(7, result.TotalDevices);
    }

    [Fact]
    public async Task OnlyACompleteFreshReadingCanShowNoAffectedDevices()
    {
        Assert.Null(await Query(null, 5));
        var reading = Reading();
        var empty = Assert.IsType<MostExposedDevicesDto>(await Query(reading, 5));
        Assert.Empty(empty.Devices);
        Assert.Equal(0, empty.TotalDevices);
        reading.Refresh.Record(Now, Now, 1);
        Assert.Null(await Query(reading, 5));
        reading.Refresh.Record(Now.AddMinutes(-16), Now.AddMinutes(-30), 0);
        Assert.Null(await Query(reading, 5));
    }
}
