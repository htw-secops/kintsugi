using Kintsugi.Application.AssetRegister;
using Kintsugi.Application.AssetRegister.Commands.PullAssetRegister;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.Hosts.Commands.ImportHostProfiles;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using static Kintsugi.Tests.Application.Baselines.BaselineTestData;

namespace Kintsugi.Tests.Application.AssetRegister;

/// <summary>
/// Each pull outcome over the real repositories (IP-1011). Only a full, healthy answer changes anything:
/// <c>disabled</c>, a 401, any other error and a short answer all keep every record and every host's person and
/// location, because "the register said nothing" must never read as "every device is unassigned".
/// </summary>
public class PullAssetRegisterTests : IAsyncLifetime
{
    private readonly ApplicationDbContext _context = Context();
    private readonly FakeRegister _register = new();
    private AssetRegisterSettingsRepository _settings = default!;
    private AssetRecordRepository _records = default!;
    private HostRepository _hosts = default!;

    public async Task InitializeAsync()
    {
        _settings = new AssetRegisterSettingsRepository(_context);
        _records = new AssetRecordRepository(_context);
        _hosts = new HostRepository(_context);
        await _settings.AddAsync(
            AssetRegisterSettings.Create(true, "https://register.example.com/v1/register", null, null), CancellationToken.None);
        await _hosts.AddAsync(new Host("PC-1", " 5cg4123abc "), CancellationToken.None);
        await _context.SaveChangesAsync();
    }

    public Task DisposeAsync() => _context.DisposeAsync().AsTask();

    private Task<AssetRegisterPullResult?> Pull() =>
        new PullAssetRegisterCommandHandler(_settings, _records, _hosts, _register, new HostEventRecorder(new HostEventRepository(_context)), _context)
            .Handle(new PullAssetRegisterCommand(), CancellationToken.None);

    private static RegisterDevice Device(
        string serial,
        RegisterHolder? holder = null,
        string? office = "Example Office",
        string? site = "Example Site",
        string? assetUrl = "https://assets.example.com/hardware/1",
        IReadOnlyList<RegisterCheck?>? checks = null,
        IReadOnlyList<RegisterWorkflow?>? workflows = null) =>
        new(serial, "A-0001", assetUrl, "https://register.example.com/device/" + serial, "In Use", "2026-10-14", holder,
            site, office, "Sam Example", "Admin Laptop", "2030-10-14", "2029-10-14T00:00:00+11:00", checks, workflows);

    private static AssetRegisterResponse Ok(params RegisterDevice?[] devices) => new("ok", "2026-12-01T09:40:00+11:00", devices);

    private static readonly RegisterHolder Pat = new("Pat Example", "pat.example@example.com");

    private async Task<Host> TheHost() => (await _hosts.GetAllAsync(CancellationToken.None)).Single();

    private async Task<AssetRegisterSettings> Settings() => (await _settings.GetAsync(CancellationToken.None))!;

    private async Task SeedTen()
    {
        _register.Next = () => Ok(Enumerable.Range(0, 9).Select(i => Device($"S{i}")).Append(Device("5CG4123ABC", Pat)).ToArray());
        Assert.Equal("ok", (await Pull())!.Status);
    }

    [Fact]
    public async Task Ok_StoresEachDevice_UpperCasedAndCapped_AndShowsChecksAsSent()
    {
        _register.Next = () => Ok(
            Device(" 5cg4123abc ", Pat,
                assetUrl: "javascript:alert(1)",
                checks: [new RegisterCheck("wrong_holder", "In use, but signed in by someone else", "Wrong holder"), null],
                workflows: [new RegisterWorkflow("claim", "Waiting for IT approval", "2026-11-28", "http://plain.example.com/")]),
            new RegisterDevice(null, "no serial", null, null, null, null, null, null, null, null, null, null, null, null, null),
            null);

        var result = await Pull();

        Assert.Equal(new AssetRegisterPullResult("ok", 1, null), result);
        var record = (await _records.GetAllAsync(CancellationToken.None)).Single();
        Assert.Equal("5CG4123ABC", record.SerialNumber);
        Assert.Equal("Sam E.", record.OfficeLeaderShortName);
        Assert.Equal(new DateOnly(2026, 10, 14), record.StatusSince);
        Assert.Equal(new DateOnly(2029, 10, 14), record.WarrantyEnd);
        Assert.Null(record.AssetUrl); // not https: never reaches the admin UI
        Assert.Equal(new AssetCheck("wrong_holder", "In use, but signed in by someone else", "Wrong holder"), record.Checks.Single());
        var workflow = record.Workflows.Single();
        Assert.Equal(("claim", "Waiting for IT approval", new DateOnly(2026, 11, 28)), (workflow.Kind, workflow.State, workflow.Since));
        Assert.Null(workflow.Url);
    }

    [Fact]
    public async Task Ok_FillsTheMatchingHostsLocationAndPerson_AndRecordsWhoChangedIt()
    {
        _register.Next = () => Ok(Device("5CG4123ABC", Pat));

        await Pull();

        var host = await TheHost();
        Assert.Equal("Example Office", host.Location);
        Assert.Equal("Pat Example", host.AssignedName);
        Assert.Equal("pat.example@example.com", host.AssignedEmail);
        var change = _context.HostEvents.Single(e => e.HostId == host.Id);
        Assert.Equal(HostEventKind.HostProfileChanged, change.Kind);
        Assert.Equal(PullAssetRegisterCommandHandler.Actor, change.Actor);
        Assert.DoesNotContain("Pat", change.Subject); // field names, never values

        // The same answer again changes nothing, so it records nothing.
        await Pull();
        Assert.Single(_context.HostEvents);
    }

    [Fact]
    public async Task ANullHolder_ClearsThePerson_ButANullOfficeAndSite_KeepTheLocation()
    {
        _register.Next = () => Ok(Device("5CG4123ABC", Pat));
        await Pull();

        _register.Next = () => Ok(Device("5CG4123ABC", holder: null, office: null, site: null));
        await Pull();

        var host = await TheHost();
        Assert.Null(host.AssignedName);
        Assert.Null(host.AssignedEmail);
        Assert.Equal("Example Office", host.Location);
    }

    [Fact]
    public async Task Disabled_KeepsEveryRecordAndEveryPerson()
    {
        await SeedTen();

        _register.Next = () => new AssetRegisterResponse("disabled", null, null);
        var result = await Pull();

        Assert.Equal(new AssetRegisterPullResult("disabled", 10, null), result);
        Assert.Equal(10, await _records.CountAsync(CancellationToken.None));
        Assert.Equal("Pat Example", (await TheHost()).AssignedName);
        Assert.Equal("disabled", (await Settings()).LastPullStatus);
    }

    [Theory]
    [InlineData("The asset register refused this server's identity (HTTP 401).")]
    [InlineData("Could not reach the asset register: connection refused")]
    public async Task AnError_A401Included_KeepsEverything_AndSaysWhy(string error)
    {
        await SeedTen();

        _register.Next = () => throw new ExternalServiceException(error);
        var result = await Pull();

        Assert.Equal("error", result!.Status);
        Assert.Equal(10, result.Count);
        Assert.Equal(10, await _records.CountAsync(CancellationToken.None));
        Assert.Equal("Pat Example", (await TheHost()).AssignedName);
        var settings = await Settings();
        Assert.Equal(error, settings.LastError);
        Assert.Equal(10, settings.LastPullCount);
    }

    [Fact]
    public async Task AShortAnswer_KeepsEverything()
    {
        await SeedTen();

        // Four of ten, with the host's holder now "nobody": exactly what half a source failing looks like.
        _register.Next = () => Ok(Device("S0"), Device("S1"), Device("S2"), Device("5CG4123ABC", holder: null));
        var result = await Pull();

        Assert.Equal("error", result!.Status);
        Assert.Contains("fewer than half", result.Error);
        Assert.Equal(10, await _records.CountAsync(CancellationToken.None));
        Assert.Equal("Pat Example", (await TheHost()).AssignedName);
    }

    [Fact]
    public async Task AnEmptyAnswer_IsShort_NotAnEmptyRegister()
    {
        await SeedTen();

        _register.Next = () => Ok();
        Assert.Equal("error", (await Pull())!.Status);
        Assert.Equal(10, await _records.CountAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("paused")]
    public async Task ANoListOrUnknownStatus_ChangesNothing(string? status)
    {
        await SeedTen();

        _register.Next = () => new AssetRegisterResponse(status, null, null);
        Assert.Equal("error", (await Pull())!.Status);
        _register.Next = () => new AssetRegisterResponse("ok", null, null);
        Assert.Equal("error", (await Pull())!.Status);

        Assert.Equal(10, await _records.CountAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AFullAnswer_DropsTheDevicesItNoLongerLists()
    {
        await SeedTen();

        _register.Next = () => Ok(Enumerable.Range(0, 7).Select(i => Device($"S{i}")).Append(Device("5CG4123ABC", Pat)).ToArray());
        Assert.Equal("ok", (await Pull())!.Status);

        Assert.Equal(8, await _records.CountAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Off_DoesNotPull()
    {
        (await Settings()).Update(false, "https://register.example.com/v1/register", null, null);
        await _context.SaveChangesAsync();

        Assert.Null(await Pull());
        Assert.Equal(0, _register.Calls);
    }

    [Fact]
    public async Task TheImport_LeavesLocationAndPersonToTheRegister_OnTheHostsItLists()
    {
        await _hosts.AddAsync(new Host("PC-2", "NOT-REGISTERED"), CancellationToken.None);
        await _context.SaveChangesAsync();
        _register.Next = () => Ok(Device("5CG4123ABC", Pat));
        await Pull();

        var rows = new[]
        {
            new HostProfileRow("5CG4123ABC", "Finance", "Old Office", "Laptop 7", "Somebody Else", "else@example.com"),
            new HostProfileRow("NOT-REGISTERED", "Finance", "Old Office", "Laptop 7", "Somebody Else", "else@example.com"),
        };
        await new ImportHostProfilesCommandHandler(_hosts, new HostEventRecorder(new HostEventRepository(_context)), _context, _records)
            .Handle(new ImportHostProfilesCommand(rows, "admin@example.com"), CancellationToken.None);

        var hosts = (await _hosts.GetAllAsync(CancellationToken.None)).ToDictionary(h => h.Hostname);
        Assert.Equal(("Finance", "Laptop 7"), (hosts["PC-1"].Department, hosts["PC-1"].Model));
        Assert.Equal(("Example Office", "Pat Example"), (hosts["PC-1"].Location, hosts["PC-1"].AssignedName));
        Assert.Equal(("Old Office", "Somebody Else"), (hosts["PC-2"].Location, hosts["PC-2"].AssignedName));
    }

    private sealed class FakeRegister : IAssetRegisterClient
    {
        public Func<AssetRegisterResponse> Next { get; set; } = () => new AssetRegisterResponse("ok", null, []);

        public int Calls { get; private set; }

        public Task<AssetRegisterResponse> FetchAsync(string endpointUrl, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Next());
        }
    }
}
