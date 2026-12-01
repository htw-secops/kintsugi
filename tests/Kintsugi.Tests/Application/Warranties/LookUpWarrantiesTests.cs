using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Warranties.Commands.LookUpWarranties;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using static Kintsugi.Tests.Application.Baselines.BaselineTestData;

namespace Kintsugi.Tests.Application.Warranties;

/// <summary>One warranty run over the real repositories, with both vendors faked: Microsoft's export claims the
/// Surfaces, HP is asked about the rest except Macs, and only a definite answer is recorded.</summary>
public class LookUpWarrantiesTests : IAsyncLifetime
{
    private static readonly DateTimeOffset HpEnd = new(2027, 3, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SurfaceEnd = new(2026, 6, 30, 0, 0, 0, TimeSpan.Zero);

    private readonly ApplicationDbContext _context = Context();
    private readonly FakeHp _hp = new();
    private readonly FakeSurface _surface = new();
    private WarrantySettingsRepository _settings = default!;

    private Host _surfaceHost = default!;
    private Host _hpHost = default!;
    private Host _dell = default!;
    private Host _flaky = default!;
    private Host _mac = default!;

    public async Task InitializeAsync()
    {
        _settings = new WarrantySettingsRepository(_context);
        await _settings.AddAsync(
            WarrantySettings.Create(true, "hp-id", "hp-secret", "contoso.onmicrosoft.com", "app-id", "app-secret", "sub-key"),
            CancellationToken.None);

        _surfaceHost = new Host("SURFACE-1", "012345678901", "Windows 11 Pro");
        _hpHost = new Host("HP-1", "5CD5428414", "Windows 11 Pro");
        _dell = new Host("DELL-1", "ABC1234", "Windows 11 Pro");
        _flaky = new Host("HP-2", "5CD0000000", "Windows 11 Pro");
        _mac = new Host("MAC-1", "C02XYZ123456", "macOS 15.1");
        _context.Hosts.AddRange(_surfaceHost, _hpHost, _dell, _flaky, _mac);
        await _context.SaveChangesAsync();

        _surface.Export = new Dictionary<string, DateTimeOffset> { ["012345678901"] = SurfaceEnd, ["999999999999"] = SurfaceEnd };
        _hp.Answers = new Dictionary<string, DateTimeOffset?> { ["5CD5428414"] = HpEnd, ["ABC1234"] = null };
    }

    public Task DisposeAsync() => _context.DisposeAsync().AsTask();

    private Task<WarrantyRunResult?> Run() =>
        new LookUpWarrantiesCommandHandler(_settings, new HostRepository(_context), _hp, _surface, _context)
            .Handle(new LookUpWarrantiesCommand(), CancellationToken.None);

    private Host Reload(Host host)
    {
        _context.ChangeTracker.Clear();
        return _context.Hosts.Single(h => h.Id == host.Id);
    }

    [Fact]
    public async Task SurfacesComeFromTheExport_HpIsAskedTheRestButMacs_AndOnlyDefiniteAnswersAreKept()
    {
        var result = await Run();

        // Not the Surface Microsoft claimed, and not the Mac.
        Assert.Equal(new[] { "5CD0000000", "5CD5428414", "ABC1234" }, _hp.Asked.Order());

        var surface = Reload(_surfaceHost);
        Assert.Equal((WarrantySettings.SourceMicrosoft, SurfaceEnd), (surface.WarrantySource, surface.WarrantyEndsUtc));

        var hp = Reload(_hpHost);
        Assert.Equal((WarrantySettings.SourceHp, HpEnd), (hp.WarrantySource, hp.WarrantyEndsUtc));

        // HP did not know it: checked, with no date and no vendor.
        var dell = Reload(_dell);
        Assert.NotNull(dell.WarrantyCheckedUtc);
        Assert.Null(dell.WarrantyEndsUtc);
        Assert.Null(dell.WarrantySource);

        // HP gave no answer at all: left to be asked again.
        Assert.Null(Reload(_flaky).WarrantyCheckedUtc);
        Assert.Null(Reload(_mac).WarrantyCheckedUtc);

        Assert.Null(result!.Error);
        Assert.Contains("Microsoft: 1 of 2 Surfaces", result.Summary);
        Assert.Contains("HP: asked about 3; 1 found, 1 not HP's, 1 failed", result.Summary);
        Assert.Equal(1, _surface.Enrolments);
        Assert.NotNull((await _settings.GetAsync(CancellationToken.None))!.SurfaceEnrolledUtc);
    }

    [Fact]
    public async Task ASecondRun_DoesNotReEnrol_OrReAskWhatWasJustAnswered()
    {
        await Run();
        _hp.Asked.Clear();

        await Run();

        Assert.Equal(1, _surface.Enrolments);
        Assert.Equal(new[] { "5CD0000000" }, _hp.Asked);
    }

    [Fact]
    public async Task HpForgettingASerialItOnceDated_KeepsTheDate()
    {
        await Run();
        _context.ChangeTracker.Clear();
        var hp = _context.Hosts.Single(h => h.Id == _hpHost.Id);
        hp.RecordWarranty(WarrantySettings.SourceHp, HpEnd, DateTimeOffset.UtcNow.AddDays(-40));
        await _context.SaveChangesAsync();
        _hp.Answers["5CD5428414"] = null;

        await Run();

        var reloaded = Reload(_hpHost);
        Assert.Equal(HpEnd, reloaded.WarrantyEndsUtc);
        Assert.True(reloaded.WarrantyCheckedUtc > DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task AVendorFailing_IsRecorded_AndTheOtherVendorsAnswersAreStillKept()
    {
        _hp.Throw = new ExternalServiceException("HP refused the client ID and secret (token request answered 401).");

        var result = await Run();

        Assert.Equal("HP: HP refused the client ID and secret (token request answered 401).", result!.Error);
        Assert.Equal(SurfaceEnd, Reload(_surfaceHost).WarrantyEndsUtc);
        Assert.Null(Reload(_dell).WarrantyCheckedUtc);
        Assert.Equal(result.Error, (await _settings.GetAsync(CancellationToken.None))!.LastError);
    }

    [Fact]
    public async Task NoExportYet_SaysSo_AndHpStillAsksEveryone()
    {
        _surface.Export = null;

        var result = await Run();

        Assert.Contains("waiting for Microsoft's first scan", result!.Summary);
        Assert.Contains("012345678901", _hp.Asked);
    }

    [Fact]
    public async Task SwitchedOff_DoesNothing()
    {
        var settings = (await _settings.GetAsync(CancellationToken.None))!;
        settings.Update(false, null, null, null, null, null, null);
        await _context.SaveChangesAsync();

        Assert.Null(await Run());
        Assert.Empty(_hp.Asked);
    }

    [Fact]
    public void Settings_ABlankSecretKeepsTheStoredOne_AndANewTenantMustBeEnrolledAgain()
    {
        var settings = WarrantySettings.Create(true, "hp-id", "hp-secret", "tenant-a", "app", "secret", "key");
        settings.MarkSurfaceEnrolled(DateTimeOffset.UtcNow);

        settings.Update(true, "hp-id", "", "tenant-a", "app", null, " ");
        Assert.Equal(("hp-secret", "secret", "key"), (settings.HpClientSecret, settings.SurfaceClientSecret, settings.SurfaceSubscriptionKey));
        Assert.NotNull(settings.SurfaceEnrolledUtc);

        settings.Update(true, "hp-id", null, "tenant-b", "app", null, null);
        Assert.Null(settings.SurfaceEnrolledUtc);
    }

    [Fact]
    public void Settings_CannotBeSwitchedOnWithNeitherVendorComplete()
    {
        Assert.Throws<DomainException>(() => WarrantySettings.Create(true, "hp-id", null, "tenant", "app", "secret", null));
        Assert.True(WarrantySettings.Create(true, null, null, "tenant", "app", "secret", "key").IsSurfaceConfigured);
    }

    [Fact]
    public void Host_AFoundWarrantyNamesItsVendorAndDate_AndAMissNamesNeither()
    {
        var host = new Host("H", "S");
        Assert.Throws<DomainException>(() => host.RecordWarranty(WarrantySettings.SourceHp, null, DateTimeOffset.UtcNow));
        Assert.Throws<DomainException>(() => host.RecordWarranty(null, HpEnd, DateTimeOffset.UtcNow));
    }

    private sealed class FakeHp : IHpWarrantyClient
    {
        public Dictionary<string, DateTimeOffset?> Answers { get; set; } = new();

        public List<string> Asked { get; } = new();

        public Exception? Throw { get; set; }

        public Task<IReadOnlyDictionary<string, DateTimeOffset?>> LookUpAsync(
            string clientId, string clientSecret, IReadOnlyList<string> serialNumbers, CancellationToken cancellationToken)
        {
            if (Throw is not null)
            {
                throw Throw;
            }

            Asked.AddRange(serialNumbers);
            return Task.FromResult<IReadOnlyDictionary<string, DateTimeOffset?>>(
                serialNumbers.Where(Answers.ContainsKey).ToDictionary(s => s, s => Answers[s]));
        }
    }

    private sealed class FakeSurface : ISurfaceWarrantyClient
    {
        public Dictionary<string, DateTimeOffset>? Export { get; set; }

        public int Enrolments { get; private set; }

        public Task EnrollAsync(SurfaceCredentials credentials, CancellationToken cancellationToken)
        {
            Enrolments++;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, DateTimeOffset>?> ExportAsync(SurfaceCredentials credentials, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, DateTimeOffset>?>(Export);
    }
}
