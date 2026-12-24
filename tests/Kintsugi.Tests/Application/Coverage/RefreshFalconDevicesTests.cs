using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Coverage;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using static Kintsugi.Tests.Application.Baselines.BaselineTestData;

namespace Kintsugi.Tests.Application.Coverage;

/// <summary>The hourly read of CrowdStrike's device list over the real repositories, with Falcon faked (IP-1320).</summary>
public class RefreshFalconDevicesTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 22, 1, 0, 0, TimeSpan.Zero);

    private readonly ApplicationDbContext _context = Context();
    private readonly FakeSource _source = new();
    private readonly SettableTime _time = new(T0);
    private FalconSettingsRepository _settings = default!;

    public async Task InitializeAsync()
    {
        _settings = new FalconSettingsRepository(_context);
        await _settings.AddAsync(FalconSettings.Create(true, "client-id", "client-secret-made-up", "https://api.crowdstrike.com", null), CancellationToken.None);
        await _context.SaveChangesAsync();
    }

    public Task DisposeAsync() => _context.DisposeAsync().AsTask();

    private sealed class FakeSource : IFalconDeviceSource
    {
        public List<FalconDeviceInfo> Devices { get; } = [];
        public ExternalServiceException? Failure { get; set; }
        public int Calls { get; private set; }

        public Task<IReadOnlyList<FalconDeviceInfo>> ListAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Failure is not null ? throw Failure : Task.FromResult<IReadOnlyList<FalconDeviceInfo>>(Devices.ToList());
        }
    }

    private static FalconDeviceInfo Info(string aid, string? serial = null) =>
        new(aid, "PC-" + aid, serial ?? "SERIAL-" + aid, "Windows", "Workstation", T0.AddDays(-30), T0, "normal", false, "7.18.1");

    private Task<FalconDevicePullResult> Run() =>
        new RefreshFalconDevicesCommandHandler(_settings, new FalconDeviceRepository(_context), _source, _context, _time)
            .Handle(new RefreshFalconDevicesCommand(), CancellationToken.None);

    private async Task<FalconSettings> Settings() => (await _context.FalconSettings.AsNoTracking().SingleAsync());

    [Fact]
    public async Task AGoodPull_ReplacesTheWholeTable_AndRecordsTheCountAndTime()
    {
        _source.Devices.AddRange([Info("a"), Info("b"), Info("c")]);
        var first = await Run();
        Assert.True(first.Succeeded);
        Assert.Equal(3, await _context.FalconDevices.CountAsync());

        _source.Devices.Clear();
        _source.Devices.AddRange([Info("b", "CHANGED-SERIAL"), Info("c"), Info("d")]);
        _time.Advance(TimeSpan.FromHours(1));
        await Run();

        var rows = await _context.FalconDevices.AsNoTracking().OrderBy(d => d.DeviceId).ToListAsync();
        Assert.Equal(["b", "c", "d"], rows.Select(r => r.DeviceId));
        Assert.Equal("CHANGED-SERIAL", rows[0].Serial);
        var settings = await Settings();
        Assert.Equal(("ok", 3, null), (settings.LastSyncStatus, settings.LastSyncDevices, settings.LastError));
        Assert.Equal(T0.AddHours(1), settings.LastSuccessUtc);
    }

    [Fact]
    public async Task AShortRead_KeepsTheHeldRows_AndRecordsTheFailure_WhileTheLastSuccessStays()
    {
        _source.Devices.AddRange([Info("a"), Info("b")]);
        await Run();

        _source.Failure = new ExternalServiceException("Falcon listed 1 device ids but reported 2: the list is incomplete, so nothing was read.");
        _time.Advance(TimeSpan.FromHours(1));
        var result = await Run();

        Assert.False(result.Succeeded);
        Assert.Equal(2, await _context.FalconDevices.CountAsync());
        var settings = await Settings();
        Assert.Equal("error", settings.LastSyncStatus);
        Assert.Contains("incomplete", settings.LastError);
        Assert.Equal(T0, settings.LastSuccessUtc);
        Assert.Equal(T0.AddHours(1), settings.LastSyncUtc);
    }

    [Fact]
    public async Task ListHoldingFewerThanHalfTheHeldRows_KeepsEveryHeldRow()
    {
        _source.Devices.AddRange(Enumerable.Range(1, 4).Select(i => Info("d" + i)));
        await Run();

        _source.Devices.Clear();
        _source.Devices.Add(Info("d1"));
        var result = await Run();
        Assert.False(result.Succeeded);
        Assert.Equal(4, await _context.FalconDevices.CountAsync());
        Assert.Contains("fewer than half", (await Settings()).LastError);

        // Exactly half is allowed.
        _source.Devices.Add(Info("d2"));
        Assert.True((await Run()).Succeeded);
        Assert.Equal(2, await _context.FalconDevices.CountAsync());
    }

    [Fact]
    public async Task NothingIsCalled_WhileTheIntegrationIsMissingOffOrNotConfigured()
    {
        var off = FalconSettings.Create(false, "client-id", "client-secret-made-up", null, null);
        var offRepo = new FalconOnly(off);
        foreach (var repo in new IFalconSettingsRepository[] { new FalconOnly(null), offRepo, new FalconOnly(FalconSettings.Create(false, null, null, null, null)) })
        {
            var result = await new RefreshFalconDevicesCommandHandler(repo, new FalconDeviceRepository(_context), _source, _context, _time)
                .Handle(new RefreshFalconDevicesCommand(), CancellationToken.None);
            Assert.False(result.Ran);
        }

        Assert.Equal(0, _source.Calls);
    }

    private sealed class FalconOnly(FalconSettings? row) : IFalconSettingsRepository
    {
        public Task<FalconSettings?> GetAsync(CancellationToken ct) => Task.FromResult(row);
        public Task AddAsync(FalconSettings settings, CancellationToken ct) => Task.CompletedTask;
    }
}
