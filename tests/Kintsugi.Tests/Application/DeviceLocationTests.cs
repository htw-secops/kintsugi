using System.Text.Json;
using FluentValidation;
using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Application.Location;
using Kintsugi.Application.Location.Commands.RecordHostLocation;
using Kintsugi.Application.Location.Commands.SetHostLocationOverride;
using Kintsugi.Application.Location.Commands.UpdateLocationSettings;
using Kintsugi.Application.Location.Queries;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Application;

// Device location (IP-1218). Coordinates are public landmarks (a capital city's GPO), never a real device's reading: the repo
// is public.
internal sealed class FakeLocationRepository : IHostLocationRepository
{
    public List<HostLocation> Rows { get; } = [];

    public Task<IReadOnlySet<DateTimeOffset>> GetExistingCapturedAsync(Guid hostId, IReadOnlyCollection<DateTimeOffset> capturedUtc, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<DateTimeOffset>>(Rows.Where(r => r.HostId == hostId && capturedUtc.Contains(r.CapturedUtc)).Select(r => r.CapturedUtc).ToHashSet());

    public Task AddRangeAsync(IEnumerable<HostLocation> readings, CancellationToken ct)
    {
        Rows.AddRange(readings);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<HostLocation>> GetLatestPerHostAsync(DateTimeOffset sinceUtc, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HostLocation>>(Rows.Where(r => r.CapturedUtc >= sinceUtc).GroupBy(r => r.HostId).Select(g => g.MaxBy(r => r.CapturedUtc)!).ToList());

    public Task<IReadOnlyList<HostLocation>> GetForHostAsync(Guid hostId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HostLocation>>(Rows.Where(r => r.HostId == hostId && r.CapturedUtc >= fromUtc && r.CapturedUtc < toUtc).OrderBy(r => r.CapturedUtc).ToList());

    public Task<HostLocation?> GetLatestForHostAsync(Guid hostId, DateTimeOffset sinceUtc, CancellationToken ct) =>
        Task.FromResult(Rows.Where(r => r.HostId == hostId && r.CapturedUtc >= sinceUtc).MaxBy(r => r.CapturedUtc));

    public DateTimeOffset? LastCutoff { get; private set; }

    public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct)
    {
        LastCutoff = cutoffUtc;
        return Task.FromResult(Rows.RemoveAll(r => r.CapturedUtc < cutoffUtc));
    }
}

public class LocationPolicyResolverTests
{
    [Fact]
    public void WithNoOverrides_TheFleetSettingApplies()
    {
        var fleet = LocationSettings.Create(true, 30, 30);
        Assert.Equal(new HostLocationPolicyDto(true, 30), LocationPolicyResolver.For(new Host("pc", "S1"), fleet));
    }

    [Fact]
    public void AHostOverrideWins_EachFieldOnItsOwn()
    {
        var fleet = LocationSettings.Create(false, 60, 30);
        var host = new Host("pc", "S1");
        host.SetLocationOverride(true, null);
        Assert.Equal(new HostLocationPolicyDto(true, 60), LocationPolicyResolver.For(host, fleet));

        host.SetLocationOverride(null, 15);
        Assert.Equal(new HostLocationPolicyDto(false, 15), LocationPolicyResolver.For(host, fleet));

        host.SetLocationOverride(false, 5);
        Assert.Equal(new HostLocationPolicyDto(false, 5), LocationPolicyResolver.For(host, LocationSettings.Create(true, 60, 30)));
    }

    [Fact]
    public void NothingSaved_IsOffEveryHour()
    {
        Assert.Equal(new HostLocationPolicyDto(false, 60), LocationPolicyResolver.For(new Host("pc", "S1"), null));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(1441)]
    [InlineData(0)]
    public void AnIntervalOutsideFiveToFourteenFortyIsRefused(int minutes)
    {
        Assert.Throws<DomainException>(() => new Host("pc", "S1").SetLocationOverride(null, minutes));
        Assert.Throws<DomainException>(() => LocationSettings.Create(true, minutes, 30));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(1440)]
    public void TheIntervalBoundsAreInclusive(int minutes)
    {
        new Host("pc", "S1").SetLocationOverride(null, minutes);
        Assert.Equal(minutes, LocationSettings.Create(true, minutes, 30).IntervalMinutes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(366)]
    public void RetentionIsOneToThreeSixtyFiveDays(int days)
    {
        Assert.Throws<DomainException>(() => LocationSettings.Create(true, 60, days));
    }

    [Fact]
    public async Task TheSettingsValidatorHoldsTheSameBounds()
    {
        var validator = new UpdateLocationSettingsCommandValidator();
        Assert.True((await validator.ValidateAsync(new UpdateLocationSettingsCommand(true, 5, 1))).IsValid);
        Assert.False((await validator.ValidateAsync(new UpdateLocationSettingsCommand(true, 4, 30))).IsValid);
        Assert.False((await validator.ValidateAsync(new UpdateLocationSettingsCommand(true, 60, 366))).IsValid);
    }

    [Fact]
    public void TheWireWordsAreCamelCase()
    {
        Assert.Equal("ipAddress", HostLocationWire.ToWire(LocationSource.IpAddress));
        Assert.Equal("networkChange", HostLocationWire.ToWire(LocationTrigger.NetworkChange));
        Assert.Equal("deviceLocationOff", HostLocationWire.ToWire(LocationStatus.DeviceLocationOff));
        Assert.Equal(LocationStatus.NoFix, HostLocationWire.Parse<LocationStatus>("noFix"));
        Assert.Null(HostLocationWire.Parse<LocationStatus>("somethingNew"));
        Assert.Null(HostLocationWire.Parse<LocationStatus>("42"));
    }
}

public class RecordHostLocationTests
{
    // Sydney GPO, a public landmark.
    private const double Lat = -33.8678;
    private const double Lon = 151.2073;

    private readonly Host _host = new("pc", "S1");
    private readonly FakeLocationRepository _readings = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<ILocationSettingsRepository> _settings = new();

    /// <summary>The fake repository adds at once, so it stands in for EF's change tracker here: rows staged but not yet saved are
    /// dropped by DiscardChanges, as a failed save's would be. <paramref name="persisted"/> is what the database already holds.</summary>
    private void DiscardDropsUnsaved(List<HostLocation> persisted) =>
        _unitOfWork.Setup(u => u.DiscardChanges()).Callback(() => _readings.Rows.RemoveAll(r => !persisted.Contains(r)));

    private RecordHostLocationCommandHandler Handler(bool enabled = true, int retentionDays = 30)
    {
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _settings.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(LocationSettings.Create(enabled, 60, retentionDays));
        return new RecordHostLocationCommandHandler(hosts.Object, _settings.Object, _readings, _unitOfWork.Object);
    }

    private static DateTimeOffset Micros(DateTimeOffset t) => new(t.UtcTicks - t.UtcTicks % 10, TimeSpan.Zero);

    private static LocationReadingRequest Reading(DateTimeOffset? at = null, double lat = Lat, double lon = Lon, double accuracy = 35, string? source = "wifi", string? trigger = "timer") =>
        new(at ?? DateTimeOffset.UtcNow.AddMinutes(-1), lat, lon, accuracy, source, trigger);

    private static RecordHostLocationCommand Report(string? status = "ok", params LocationReadingRequest[] readings) =>
        new("S1", readings, status, null);

    [Fact]
    public async Task AValidReadingIsStored_AndTheAnswerCarriesTheEffectiveSetting()
    {
        var result = await Handler().Handle(Report("ok", Reading()), CancellationToken.None);

        Assert.Equal((1, 0), (result.Accepted, result.Skipped));
        Assert.Equal(new HostLocationPolicyDto(true, 60), result.Location);
        var row = Assert.Single(_readings.Rows);
        Assert.Equal((LocationSource.Wifi, LocationTrigger.Timer), (row.Source, row.Trigger));
        Assert.Equal(LocationStatus.Ok, _host.LocationStatus);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(-90.1, 0, 10)]
    [InlineData(90.1, 0, 10)]
    [InlineData(0, -180.1, 10)]
    [InlineData(0, 180.1, 10)]
    [InlineData(0, 0, -1)]
    [InlineData(0, 0, 100_001)]
    [InlineData(double.NaN, 0, 10)]
    public async Task AnImplausibleReadingIsSkippedAndCounted_WithoutFailingTheBatch(double lat, double lon, double accuracy)
    {
        var result = await Handler().Handle(Report("ok", Reading(lat: lat, lon: lon, accuracy: accuracy), Reading(DateTimeOffset.UtcNow.AddMinutes(-2))), CancellationToken.None);

        Assert.Equal((1, 1), (result.Accepted, result.Skipped));
        Assert.Single(_readings.Rows);
    }

    [Fact]
    public async Task TheBoundsThemselvesAreAccepted()
    {
        var now = DateTimeOffset.UtcNow;
        var result = await Handler().Handle(Report("ok",
            Reading(now.AddMinutes(-1), -90, -180, 0), Reading(now.AddMinutes(-2), 90, 180, 100_000)), CancellationToken.None);
        Assert.Equal(2, result.Accepted);
    }

    [Fact]
    public async Task AReadingMoreThanFiveMinutesInTheFutureIsSkipped_ButOneSlightlyAheadIsKept()
    {
        var now = DateTimeOffset.UtcNow;
        var result = await Handler().Handle(Report("ok", Reading(now.AddMinutes(6)), Reading(now.AddMinutes(4))), CancellationToken.None);

        Assert.Equal((1, 1), (result.Accepted, result.Skipped));
    }

    [Fact]
    public async Task AReadingOlderThanTheRetentionIsSkipped()
    {
        var result = await Handler(retentionDays: 7).Handle(
            Report("ok", Reading(DateTimeOffset.UtcNow.AddDays(-8)), Reading(DateTimeOffset.UtcNow.AddDays(-6))), CancellationToken.None);

        Assert.Equal((1, 1), (result.Accepted, result.Skipped));
    }

    [Fact]
    public async Task ABatchSentAgainAfterATimeoutIsNotDuplicated_NorIsADuplicateWithinABatch()
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        var handler = Handler();

        var first = await handler.Handle(Report("ok", Reading(at), Reading(at)), CancellationToken.None);
        var again = await handler.Handle(Report("ok", Reading(at)), CancellationToken.None);

        Assert.Equal((1, 1), (first.Accepted, first.Skipped));
        Assert.Equal((0, 1), (again.Accepted, again.Skipped));
        Assert.Single(_readings.Rows);
    }

    [Fact]
    public async Task ASubMicrosecondTimestampIsKeptAtMicrosecondPrecision_SoAResentBatchMatchesItsStoredRows()
    {
        // 100 ns ticks, as a Windows DateTimeOffset or a nanosecond RFC 3339 string can carry; Postgres keeps microseconds.
        var at = new DateTimeOffset(DateTime.UtcNow.Ticks / 10 * 10 + 7, TimeSpan.Zero).AddMinutes(-10);
        var handler = Handler();

        var first = await handler.Handle(Report("ok", Reading(at)), CancellationToken.None);
        var again = await handler.Handle(Report("ok", Reading(at)), CancellationToken.None);

        Assert.Equal(1, first.Accepted);
        Assert.Equal((0, 1), (again.Accepted, again.Skipped));
        Assert.Equal(0, Assert.Single(_readings.Rows).CapturedUtc.Ticks % 10);
        // Two ticks that differ only below a microsecond are one reading.
        var two = await handler.Handle(Report("ok", Reading(at.AddTicks(1).AddMinutes(-5)), Reading(at.AddTicks(2).AddMinutes(-5))), CancellationToken.None);
        Assert.Equal((1, 1), (two.Accepted, two.Skipped));
    }

    [Fact]
    public async Task ABatchRacingItsOwnRetryOnTheUniqueIndexIsAcceptedNotA500()
    {
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _settings.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(LocationSettings.Create(true, 60, 30));
        var clash = new InvalidOperationException("duplicate key");
        var saves = 0;
        _unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns(() => ++saves == 1 ? throw clash : Task.FromResult(1));
        _unitOfWork.Setup(u => u.IsUniqueViolation(clash)).Returns(true);
        DiscardDropsUnsaved([]);
        var handler = new RecordHostLocationCommandHandler(hosts.Object, _settings.Object, _readings, _unitOfWork.Object);

        var result = await handler.Handle(Report("noFix", Reading()), CancellationToken.None);

        Assert.Equal((1, 0), (result.Accepted, result.Skipped));
        Assert.Equal(2, saves); // the status is saved again after the failed save was discarded
        _unitOfWork.Verify(u => u.DiscardChanges(), Times.Once);
        Assert.Equal(LocationStatus.NoFix, _host.LocationStatus);
    }

    [Fact]
    public async Task ARetryThatRacesTheWinnerAndCarriesAnExtraReading_StoresTheExtraOne()
    {
        var shared = DateTimeOffset.UtcNow.AddMinutes(-10);
        var extra = DateTimeOffset.UtcNow.AddMinutes(-2);
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _settings.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(LocationSettings.Create(true, 60, 30));
        var clash = new InvalidOperationException("duplicate key");
        var saves = 0;
        var persisted = new List<HostLocation>();
        DiscardDropsUnsaved(persisted);
        // The first save loses to the original request, which stores only the shared reading, as the database would.
        _unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            if (++saves == 1)
            {
                var winner = HostLocation.Record(_host.Id, Micros(shared), DateTimeOffset.UtcNow, Lat, Lon, 35, LocationSource.Wifi, LocationTrigger.Timer);
                persisted.Add(winner);
                _readings.Rows.Add(winner);
                throw clash;
            }

            return Task.FromResult(1);
        });
        _unitOfWork.Setup(u => u.IsUniqueViolation(clash)).Returns(true);
        var handler = new RecordHostLocationCommandHandler(hosts.Object, _settings.Object, _readings, _unitOfWork.Object);

        var result = await handler.Handle(Report("ok", Reading(shared), Reading(extra)), CancellationToken.None);

        Assert.Equal((1, 1), (result.Accepted, result.Skipped)); // the extra one is stored; the shared one was the winner's
        Assert.Equal(2, saves);
        Assert.Equal(2, _readings.Rows.Count);
        Assert.Contains(_readings.Rows, r => r.CapturedUtc == Micros(extra));
        Assert.Equal(LocationStatus.Ok, _host.LocationStatus);
    }

    [Fact]
    public async Task AUniqueViolationOnTheSecondSaveToo_Throws()
    {
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _settings.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(LocationSettings.Create(true, 60, 30));
        var clash = new InvalidOperationException("duplicate key");
        _unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(clash);
        _unitOfWork.Setup(u => u.IsUniqueViolation(clash)).Returns(true);
        var handler = new RecordHostLocationCommandHandler(hosts.Object, _settings.Object, _readings, _unitOfWork.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.Handle(Report("ok", Reading()), CancellationToken.None));
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task AnyOtherSaveFailureStillFails()
    {
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _settings.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(LocationSettings.Create(true, 60, 30));
        _unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));
        var handler = new RecordHostLocationCommandHandler(hosts.Object, _settings.Object, _readings, _unitOfWork.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.Handle(Report("ok", Reading()), CancellationToken.None));
    }

    [Fact]
    public async Task ADisabledHostStoresNothing_ButItsStatusIsRecorded()
    {
        var result = await Handler(enabled: false).Handle(
            new RecordHostLocationCommand("S1", [Reading()], "deviceLocationOff", new string('x', 800)), CancellationToken.None);

        Assert.Equal((0, 1), (result.Accepted, result.Skipped));
        Assert.False(result.Location.Enabled);
        Assert.Empty(_readings.Rows);
        Assert.Equal(LocationStatus.DeviceLocationOff, _host.LocationStatus);
        Assert.Equal(500, _host.LocationStatusDetail!.Length); // truncated, not refused
        Assert.NotNull(_host.LocationStatusUtc);
    }

    [Fact]
    public async Task APerHostOverrideTurnsCollectionOnOverAnOffFleet()
    {
        _host.SetLocationOverride(true, 15);
        var result = await Handler(enabled: false).Handle(Report("ok", Reading()), CancellationToken.None);

        Assert.Equal(1, result.Accepted);
        Assert.Equal(new HostLocationPolicyDto(true, 15), result.Location);
    }

    [Fact]
    public async Task AnEmptyBatchIsAStatusOnlyReport()
    {
        var result = await Handler().Handle(new RecordHostLocationCommand("S1", [], "accessDenied", "blocked"), CancellationToken.None);

        Assert.Equal((0, 0), (result.Accepted, result.Skipped));
        Assert.Equal(LocationStatus.AccessDenied, _host.LocationStatus);
        Assert.Equal("blocked", _host.LocationStatusDetail);
    }

    [Fact]
    public async Task AWordTheServerDoesNotKnowIsMappedNotRefused()
    {
        await Handler().Handle(new RecordHostLocationCommand("S1", [Reading(source: "quantum", trigger: "solstice")], "brandNew", null), CancellationToken.None);

        var row = Assert.Single(_readings.Rows);
        Assert.Equal((LocationSource.Unknown, LocationTrigger.Timer), (row.Source, row.Trigger));
        Assert.Equal(LocationStatus.Error, _host.LocationStatus);
    }

    [Fact]
    public async Task OnlyAShapeErrorIsRefused_AMissingSerialOrMoreThan500Readings()
    {
        var validator = new RecordHostLocationCommandValidator();
        var many = Enumerable.Range(0, 501).Select(i => Reading(DateTimeOffset.UtcNow.AddSeconds(-i))).ToList();

        Assert.False((await validator.ValidateAsync(new RecordHostLocationCommand("", [], "ok", null))).IsValid);
        Assert.False((await validator.ValidateAsync(new RecordHostLocationCommand("S1", many, "ok", null))).IsValid);
        Assert.True((await validator.ValidateAsync(new RecordHostLocationCommand("S1", many.Take(500).ToList(), "ok", null))).IsValid);
        // A bad coordinate is not a shape error: the handler skips it.
        Assert.True((await validator.ValidateAsync(new RecordHostLocationCommand("S1", [Reading(lat: 999)], "ok", null))).IsValid);
        Assert.True((await validator.ValidateAsync(new RecordHostLocationCommand("S1", null, "ok", null))).IsValid);
    }

    [Fact]
    public async Task TheRequestBindsFromTheContractsJson()
    {
        const string body = """
            { "serialNumber": "S1",
              "readings": [ { "capturedUtc": "2026-12-16T03:04:05Z", "latitude": -34.9285, "longitude": 138.6007,
                              "accuracyMetres": 35.0, "source": "ipAddress", "trigger": "networkChange" } ],
              "status": "noFix", "statusDetail": null }
            """;
        var command = JsonSerializer.Deserialize<RecordHostLocationCommand>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.Equal("S1", command.SerialNumber);
        Assert.Equal("ipAddress", command.Readings![0].Source);
        Assert.Equal("networkChange", command.Readings[0].Trigger);
        Assert.Equal("noFix", command.Status);
    }
}

public class LocationCheckInTests
{
    private static async Task<CreateHostResult> CheckIn(Host host, LocationSettings? fleet)
    {
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetBySerialNumberAsync(host.SerialNumber, It.IsAny<CancellationToken>())).ReturnsAsync(host);
        var settings = new Mock<ILocationSettingsRepository>();
        settings.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(fleet);
        var handler = new CreateHostCommandHandler(
            hosts.Object, Mock.Of<IUnitOfWork>(), Mock.Of<ICheckInLoadBalancer>(), Mock.Of<IPatchFailureRepository>(),
            Mock.Of<IRestartPolicyRepository>(), CheckInDoubles.Baselines(), settings.Object);
        return await handler.Handle(new CreateHostCommand(host.Hostname, host.SerialNumber), CancellationToken.None);
    }

    [Fact]
    public async Task TheCheckInAnswerCarriesTheHostsEffectiveLocationSetting()
    {
        var host = new Host("pc", "S1", "Windows 11 Pro");
        var off = await CheckIn(host, null);
        Assert.Equal(new HostLocationPolicyDto(false, 60), off.Location);

        host.SetLocationOverride(true, 10);
        var on = await CheckIn(host, LocationSettings.Create(false, 60, 30));
        Assert.Equal(new HostLocationPolicyDto(true, 10), on.Location);

        var json = JsonSerializer.Serialize(on, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"location\":{\"enabled\":true,\"intervalMinutes\":10}", json);
    }
}

public class HostLocationPrunerTests
{
    [Fact]
    public async Task OnlyRowsPastTheRetentionAreDeleted()
    {
        var host = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
        var readings = new FakeLocationRepository();
        foreach (var days in new[] { 31, 29, 1 })
        {
            readings.Rows.Add(HostLocation.Record(host, now.AddDays(-days), now, -33.8678, 151.2073, 10, LocationSource.Wifi, LocationTrigger.Timer));
        }

        var settings = new Mock<ILocationSettingsRepository>();
        settings.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(LocationSettings.Create(true, 60, 30));

        var removed = await new HostLocationPruner(readings, settings.Object).PruneAsync(now, CancellationToken.None);

        Assert.Equal(1, removed);
        Assert.Equal(now.AddDays(-30), readings.LastCutoff);
        Assert.Equal(2, readings.Rows.Count);
    }

    [Fact]
    public async Task WithNothingSaved_ThirtyDaysApply()
    {
        var readings = new FakeLocationRepository();
        var now = DateTimeOffset.UtcNow;
        await new HostLocationPruner(readings, Mock.Of<ILocationSettingsRepository>()).PruneAsync(now, CancellationToken.None);
        Assert.Equal(now.AddDays(-30), readings.LastCutoff);
    }
}

public class AdminLocationQueryTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public async Task TheLatestViewHoldsOneRowPerHost_WithTheShortNameNotTheFullOne()
    {
        var host = new Host("pc-1", "S1");
        host.SetProfile(assignedName: "Alex Morgan");
        var other = new Host("pc-2", "S2");
        other.RecordLoggedInUser("kim");
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([host, other]);
        var readings = new FakeLocationRepository();
        readings.Rows.Add(HostLocation.Record(host.Id, Now.AddHours(-2), Now, -33.8678, 151.2073, 10, LocationSource.Wifi, LocationTrigger.Timer));
        readings.Rows.Add(HostLocation.Record(host.Id, Now.AddMinutes(-5), Now, -33.8679, 151.2074, 12, LocationSource.Satellite, LocationTrigger.Wake));
        readings.Rows.Add(HostLocation.Record(other.Id, Now.AddMinutes(-9), Now, -37.8136, 144.9631, 50, LocationSource.IpAddress, LocationTrigger.Timer));
        var settings = Mock.Of<ILocationSettingsRepository>();

        var rows = await new GetLatestLocationsQueryHandler(hosts.Object, settings, readings).Handle(new GetLatestLocationsQuery(), CancellationToken.None);

        Assert.Equal(2, rows.Count);
        var first = rows.Single(r => r.HostName == "pc-1");
        Assert.Equal("Alex M.", first.Person);
        Assert.Equal(("satellite", "wake"), (first.Source, first.Trigger));
        Assert.Equal("kim", rows.Single(r => r.HostName == "pc-2").Person);
    }

    [Fact]
    public async Task AHostWithNoAssignedPersonOrUserHasNoPerson()
    {
        var host = new Host("pc-1", "S1");
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([host]);
        var readings = new FakeLocationRepository();
        readings.Rows.Add(HostLocation.Record(host.Id, Now.AddMinutes(-5), Now, -33.8678, 151.2073, 10, LocationSource.Wifi, LocationTrigger.Timer));

        var rows = await new GetLatestLocationsQueryHandler(hosts.Object, Mock.Of<ILocationSettingsRepository>(), readings)
            .Handle(new GetLatestLocationsQuery(), CancellationToken.None);

        Assert.Null(Assert.Single(rows).Person);
    }

    [Fact]
    public async Task AHistorySpanOverThirtyOneDaysIsRefused()
    {
        var validator = new GetHostLocationsQueryValidator();
        Assert.True((await validator.ValidateAsync(new GetHostLocationsQuery(Guid.NewGuid(), Now.AddDays(-31), Now))).IsValid);
        Assert.False((await validator.ValidateAsync(new GetHostLocationsQuery(Guid.NewGuid(), Now.AddDays(-32), Now))).IsValid);
        Assert.False((await validator.ValidateAsync(new GetHostLocationsQuery(Guid.NewGuid(), Now, Now.AddDays(-1)))).IsValid);
    }

    [Fact]
    public async Task AHostsHistoryIsInTimeOrder()
    {
        var host = new Host("pc-1", "S1");
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetByIdAsync(host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(host);
        var readings = new FakeLocationRepository();
        readings.Rows.Add(HostLocation.Record(host.Id, Now.AddHours(-1), Now, -33.8, 151.2, 10, LocationSource.Wifi, LocationTrigger.Timer));
        readings.Rows.Add(HostLocation.Record(host.Id, Now.AddHours(-3), Now, -33.9, 151.2, 10, LocationSource.Wifi, LocationTrigger.Timer));

        var rows = await new GetHostLocationsQueryHandler(hosts.Object, readings)
            .Handle(new GetHostLocationsQuery(host.Id, Now.AddDays(-1), Now), CancellationToken.None);

        Assert.Equal([-33.9, -33.8], rows.Select(r => r.Latitude));
    }

    [Fact]
    public async Task SettingAnOverride_ReturnsTheEffectiveSetting_AndNullClearsIt()
    {
        var host = new Host("pc-1", "S1");
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetByIdAsync(host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(host);
        var settings = new Mock<ILocationSettingsRepository>();
        settings.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(LocationSettings.Create(false, 60, 30));
        var handler = new SetHostLocationOverrideCommandHandler(hosts.Object, settings.Object, new FakeLocationRepository(), Mock.Of<IUnitOfWork>());

        var on = await handler.Handle(new SetHostLocationOverrideCommand(host.Id, true, 20), CancellationToken.None);
        Assert.Equal((true, 20, new HostLocationPolicyDto(true, 20)), (on.EnabledOverride, on.IntervalMinutesOverride, on.Effective));

        var cleared = await handler.Handle(new SetHostLocationOverrideCommand(host.Id, null, null), CancellationToken.None);
        Assert.Equal(new HostLocationPolicyDto(false, 60), cleared.Effective);
        Assert.Null(cleared.EnabledOverride);
    }

    [Fact]
    public async Task TheOverrideValidatorRefusesAnOutOfRangeInterval()
    {
        var validator = new SetHostLocationOverrideCommandValidator();
        Assert.False((await validator.ValidateAsync(new SetHostLocationOverrideCommand(Guid.NewGuid(), null, 4))).IsValid);
        Assert.True((await validator.ValidateAsync(new SetHostLocationOverrideCommand(Guid.NewGuid(), null, null))).IsValid);
    }
}
