using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SnipeIt;
using Kintsugi.Application.SnipeIt.Commands.SyncSnipeItAssets;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using static Kintsugi.Tests.Application.Baselines.BaselineTestData;

namespace Kintsugi.Tests.Application.SnipeIt;

/// <summary>
/// One Snipe-IT sync run over the real repositories with Snipe faked (IP-1136). Every value is made up: the repo is
/// public, so no real serial, field id or host appears here.
/// </summary>
public partial class SyncSnipeItAssetsTests : IAsyncLifetime
{
    private const string RamColumn = "_snipeit_memory_901";
    private const string CpuColumn = "_snipeit_cpu_902";
    private const string MonitorlessColumn = "_snipeit_sim_status_903";
    private const string SyncedColumn = "_snipeit_last_synced_904";
    private const string DisksColumn = "_snipeit_disks_905";

    private const string FullInventory = """
        {"machine":{"manufacturer":"HP","model":"HP ProBook 440 G9","memoryBytes":17179869184,"cpu":"12th Gen Intel(R) Core(TM) i5-1235U",
         "systemDiskBytes":512110190592,"batteryPresent":true,"domainJoined":false,"diskSerials":["DISK-0001"]},
         "cellular":{"simStatus":"installed","carrier":"Example Mobile"}}
        """;

    private const string ModelName = "HP ProBook 440 G9 i5/16/512";

    private static readonly DateTimeOffset Reported = new(2026, 12, 10, 5, 0, 0, TimeSpan.Zero);

    private readonly ApplicationDbContext _context = Context();
    private readonly FakeSnipe _snipe = new();
    private SnipeItSettingsRepository _settings = default!;

    public async Task InitializeAsync()
    {
        _settings = new SnipeItSettingsRepository(_context);
        await _settings.AddAsync(SnipeItSettings.Create(Values(dryRun: false), SnipeItFacts.Keys), CancellationToken.None);
        await _context.SaveChangesAsync();
        _snipe.Models.Add(new SnipeItItem(50, ModelName));
        _snipe.Manufacturers.Add(new SnipeItItem(7, "HP"));
    }

    public Task DisposeAsync() => _context.DisposeAsync().AsTask();

    private static SnipeItSettingsValues Values(bool dryRun) => new(
        "https://snipe.example.com", "snipe-token", true, dryRun, 12, 13, 17, 3,
        new Dictionary<string, string>
        {
            [SnipeItFacts.Ram] = RamColumn,
            [SnipeItFacts.Cpu] = CpuColumn,
            [SnipeItFacts.SimStatus] = MonitorlessColumn,
            [SnipeItFacts.LastSynced] = SyncedColumn,
            [SnipeItFacts.DiskSerials] = DisksColumn,
        },
        null);

    private async Task<Host> AddHost(string name, string serial, string? inventory = FullInventory, string os = "Windows 11 Pro")
    {
        var host = new Host(name, serial, os, "192.0.2.10");
        if (inventory is not null)
        {
            host.RecordHardwareInventory(inventory, Reported);
        }

        _context.Hosts.Add(host);
        await _context.SaveChangesAsync();
        return host;
    }

    /// <summary>An asset already holding everything <see cref="FullInventory"/> says, so a run finds nothing to change.</summary>
    private SnipeItAsset UpToDate(int id, string name, string serial) => _snipe.Add(new SnipeItAsset(id, serial, name, "TAG-" + id, 50, ModelName,
        new Dictionary<string, string?>
        {
            [RamColumn] = "16 GB",
            [CpuColumn] = "12th Gen Intel(R) Core(TM) i5-1235U",
            [MonitorlessColumn] = "Yes - SIM Installed (Example Mobile)",
            [SyncedColumn] = "2026-12-10 05:00 UTC",
            [DisksColumn] = "DISK-0001",
        }));

    private async Task SetDryRun(bool dryRun)
    {
        var settings = (await _settings.GetAsync(CancellationToken.None))!;
        settings.Update(Values(dryRun), SnipeItFacts.Keys);
        await _context.SaveChangesAsync();
    }

    /// <summary>"Allow this run once": a run that changes most of what it matched, or creates a monitor while matching
    /// nothing, trips the breaker, so a test of what such a run writes arms it first.</summary>
    private async Task AllowOnce()
    {
        (await _settings.GetAsync(CancellationToken.None))!.AllowNextRunOnce();
        await _context.SaveChangesAsync();
    }

    private Task<SnipeItRunReport> Run() =>
        new SyncSnipeItAssetsCommandHandler(_settings, new HostRepository(_context), _snipe, _context, new PrinterRepository(_context), new SnipeItAssetSnapshotRepository(_context))
            .Handle(new SyncSnipeItAssetsCommand(), CancellationToken.None);

    [Fact]
    public async Task AMatchedAsset_GetsOnlyWhatDiffers_AndNeverItsTagLocationStatusOrCheckout()
    {
        await AddHost("PC-0001", "SERIAL0001");
        var asset = UpToDate(101, "OLD-NAME", "serial0001 ");
        ((Dictionary<string, string?>)asset.CustomFields)[CpuColumn] = "Old CPU";

        // Ten up-to-date assets around it, so one change stays under the breaker.
        for (var i = 2; i <= 11; i++)
        {
            await AddHost($"PC-{i:0000}", $"SERIAL{i:0000}");
            UpToDate(100 + i, $"PC-{i:0000}", $"SERIAL{i:0000}");
        }

        var report = await Run();

        var (id, written) = Assert.Single(_snipe.Updates);
        Assert.Equal(101, id);
        Assert.Equal(new[] { CpuColumn, "name" }, written.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("PC-0001", written["name"]);
        foreach (var forbidden in new[] { "asset_tag", "status_id", "rtd_location_id", "location_id", "assigned_to", "serial" })
        {
            Assert.DoesNotContain(forbidden, written.Keys);
        }

        Assert.Empty(_snipe.Created);
        Assert.Equal((11, 1, 10, 0), (report.Matched, report.Updated, report.Unchanged, report.Failed));
        Assert.True(report.Succeeded);
    }

    [Fact]
    public async Task APartTheInventoryLacks_LeavesSnipeAsItIs_NeverClearsIt()
    {
        // The reviewer's rule carried from IP-1135: a flaky read arrives blank, and blank is "unknown", not "removed".
        // No cellular part, no disk serials, no CPU: the SIM, disk and CPU fields keep what Snipe holds.
        await AddHost("PC-0001", "SERIAL0001", """
            {"machine":{"manufacturer":"HP","model":"HP ProBook 440 G9","memoryBytes":17179869184,"batteryPresent":true,"diskSerials":[]}}
            """);
        var asset = UpToDate(101, "PC-0001", "SERIAL0001");

        var report = await Run();

        Assert.Empty(_snipe.Updates);
        Assert.Equal("Yes - SIM Installed (Example Mobile)", asset.CustomFields[MonitorlessColumn]);
        Assert.Equal("DISK-0001", asset.CustomFields[DisksColumn]);
        // No CPU means no model name either: the model is left alone rather than renamed to a guess.
        Assert.Equal(50, asset.ModelId);
        Assert.Equal(1, report.Unchanged);
    }

    [Fact]
    public async Task ASerialOnTwoAssets_IsSkippedAndListed_AndNeitherIsTouched()
    {
        await AddHost("PC-0001", "SERIAL0001");
        UpToDate(101, "OTHER-A", "SERIAL0001");
        UpToDate(102, "OTHER-B", " serial0001");

        var report = await Run();

        Assert.Empty(_snipe.Updates);
        Assert.Empty(_snipe.Created);
        var skip = Assert.Single(report.Skipped);
        Assert.Equal("PC-0001", skip.Hostname);
        Assert.Contains("Ambiguous", skip.Reason);
        Assert.Contains("101, 102", skip.Reason);
    }

    [Fact]
    public async Task TheBreaker_StopsARunChangingMoreThanATenth_LastSyncedAloneNeverTripsIt_AndAllowOnceIsSpent()
    {
        for (var i = 1; i <= 5; i++)
        {
            await AddHost($"PC-{i:0000}", $"SERIAL{i:0000}");
            var asset = UpToDate(100 + i, $"PC-{i:0000}", $"SERIAL{i:0000}");
            // Every asset's last-synced is old: that alone must not count.
            ((Dictionary<string, string?>)asset.CustomFields)[SyncedColumn] = "2026-12-09 05:00 UTC";
        }

        var report = await Run();
        Assert.False(report.Breaker!.Tripped);
        Assert.Equal(5, _snipe.Updates.Count);
        Assert.All(_snipe.Updates, u => Assert.Equal([SyncedColumn], u.Values.Keys));

        // Now one real change in five is 20%: tripped, nothing written, and the report says why.
        _snipe.Updates.Clear();
        ((Dictionary<string, string?>)_snipe.Assets[101].CustomFields)[RamColumn] = "8 GB";
        report = await Run();
        Assert.True(report.Breaker!.Tripped);
        Assert.False(report.Breaker.Overridden);
        Assert.False(report.Succeeded);
        Assert.Contains("change 1 of 5 matched assets", report.Error);
        Assert.Empty(_snipe.Updates);
        Assert.Single(report.Plan);

        // "Allow this run once" lets exactly the next real run through.
        (await _settings.GetAsync(CancellationToken.None))!.AllowNextRunOnce();
        await _context.SaveChangesAsync();
        report = await Run();
        Assert.True(report.Breaker!.Overridden);
        Assert.Single(_snipe.Updates);
        Assert.False((await _settings.GetAsync(CancellationToken.None))!.AllowNextRun);

        _snipe.Updates.Clear();
        ((Dictionary<string, string?>)_snipe.Assets[102].CustomFields)[RamColumn] = "8 GB";
        report = await Run();
        Assert.True(report.Breaker!.Tripped);
        Assert.Empty(_snipe.Updates);
    }

    [Fact]
    public async Task ADryRun_WritesNothing_AndStoresThePlan_OldToNew()
    {
        await SetDryRun(true);
        await AddHost("PC-0001", "SERIAL0001");
        var asset = UpToDate(101, "PC-0001", "SERIAL0001");
        ((Dictionary<string, string?>)asset.CustomFields)[RamColumn] = "8 GB";
        await AddHost("PC-NEW", "SERIAL0099");
        _snipe.Models.Clear();

        var report = await Run();

        Assert.Empty(_snipe.Updates);
        Assert.Empty(_snipe.Created);
        Assert.Empty(_snipe.CreatedModels);
        Assert.Empty(_snipe.CreatedManufacturers);
        Assert.True(report.DryRun);
        Assert.Equal((1, 1), (report.NotInSnipe, report.Updated));

        var update = Assert.Single(report.Plan);
        Assert.Equal("update", update.Action);
        Assert.Contains(update.Changes, c => c is { Field: "RAM", Old: "8 GB", New: "16 GB" });
        Assert.DoesNotContain(update.Changes, c => c.Field == "Model");
        Assert.Equal("PC-NEW", Assert.Single(report.NotInSnipeHosts!).Hostname);

        var stored = SnipeItRunReport.FromJson((await _settings.GetAsync(CancellationToken.None))!.LastRunJson);
        Assert.Equal(report.Plan.Count, stored!.Plan.Count);
    }

    [Fact]
    public async Task AWriteThatDoesNotReadBackAsWritten_IsReportedAsAFailure()
    {
        await AddHost("PC-0001", "SERIAL0001");
        var asset = UpToDate(101, "PC-0001", "SERIAL0001");
        ((Dictionary<string, string?>)asset.CustomFields)[RamColumn] = "8 GB";
        for (var i = 2; i <= 11; i++)
        {
            await AddHost($"PC-{i:0000}", $"SERIAL{i:0000}");
            UpToDate(100 + i, $"PC-{i:0000}", $"SERIAL{i:0000}");
        }

        // Some Snipe versions accept an unknown custom field and silently drop it.
        _snipe.Drops.Add(RamColumn);

        var report = await Run();

        Assert.Single(_snipe.Updates);
        Assert.Equal((1, 0), (report.Failed, report.Updated));
        var failure = Assert.Single(report.Failures);
        Assert.Contains("did not keep", failure);
        Assert.Contains(RamColumn, failure);
    }

    [Fact]
    public async Task APcWhoseAssetIsRetiredOrUndeployable_IsListedWithItsStatus_AndCountedPerStatus_AndNothingIsRemoved()
    {
        await AddHost("PC-RETIRED", "SERIAL0001");
        await AddHost("PC-LOST", "SERIAL0002");
        await AddHost("PC-LIVE", "SERIAL0003");
        foreach (var (id, serial, status, type) in new[]
                 {
                     (101, "SERIAL0001", "Retired - Awaiting Certificate", "archived"),
                     (102, "SERIAL0002", "Missing - Lost or Stolen", "undeployable"),
                     (103, "SERIAL0003", "Deployed", "deployable"),
                 })
        {
            UpToDate(id, "PC-" + id, serial);
            _snipe.Assets[id] = _snipe.Assets[id] with { StatusName = status, StatusType = type };
        }

        var report = await Run();

        Assert.Equal(
            new[] { ("PC-LOST", "Missing - Lost or Stolen"), ("PC-RETIRED", "Retired - Awaiting Certificate") },
            report.StatusHosts!.Select(h => (h.Hostname, h.Status)).Order().ToArray());
        Assert.Equal(1, report.StatusCounts!["Deployed"]);
        Assert.Equal(3, report.StatusCounts.Values.Sum());
        Assert.Empty(_snipe.Updates);
    }

    [Fact]
    public async Task APcWhoseOnlyAssetIsArchived_IsListedWithItsStatus_NotAsMissingFromSnipe_AndAPendingStatusIsListedToo()
    {
        await AddHost("PC-DISPOSED", "SERIAL0001");
        await AddHost("PC-PENDING", "SERIAL0002");
        _snipe.Archived.Add(new SnipeItAsset(201, "SERIAL0001", "PC-DISPOSED", "TAG-201", null, null, new Dictionary<string, string?>(),
            StatusName: "Retired - Disposed", StatusType: "archived"));
        UpToDate(102, "PC-PENDING", "SERIAL0002");
        _snipe.Assets[102] = _snipe.Assets[102] with { StatusName = "In Stock - Pending Disposal", StatusType = "pending" };

        var report = await Run();

        Assert.Equal(0, report.NotInSnipe);
        Assert.Equal(
            new[] { ("PC-DISPOSED", "Retired - Disposed"), ("PC-PENDING", "In Stock - Pending Disposal") },
            report.StatusHosts!.Select(h => (h.Hostname, h.Status)).Order().ToArray());
    }

    [Fact]
    public async Task AnUnmatchedPc_IsListedNotInSnipe_InARealRunAndADryRun_AndNothingIsCreated()
    {
        // IP-1138: Snipe owns the tag (a sticker recorded at provisioning), so a PC Snipe lacks is listed for a technician,
        // never created with a placeholder tag. No create, no model, no manufacturer, whatever the run.
        _snipe.Models.Clear();
        _snipe.Manufacturers.Clear();
        var host = await AddHost("PC-NEW", " SERIAL0099 ");
        host.RecordHeartbeat(HostStatus.Online);
        await _context.SaveChangesAsync();
        await AllowOnce();

        foreach (var dryRun in new[] { false, true })
        {
            await SetDryRun(dryRun);
            var report = await Run();

            Assert.Empty(_snipe.Created);
            Assert.Empty(_snipe.CreatedModels);
            Assert.Empty(_snipe.CreatedManufacturers);
            Assert.Empty(_snipe.Updates);
            Assert.True(report.Succeeded, report.Error);
            Assert.Equal(dryRun, report.DryRun);
            Assert.Equal((1, 0, 0, 0), (report.NotInSnipe, report.Matched, report.Failed, report.Breaker!.Creating));
            Assert.Empty(report.Plan);
            Assert.Empty(report.Skipped);
            Assert.Empty(report.Failures);
            var missing = Assert.Single(report.NotInSnipeHosts!);
            Assert.Equal(("PC-NEW", "SERIAL0099", host.LastSeenUtc), (missing.Hostname, missing.Serial, missing.LastSeenUtc));
            Assert.NotNull(missing.LastSeenUtc);

            var stored = SnipeItRunReport.FromJson((await _settings.GetAsync(CancellationToken.None))!.LastRunJson);
            Assert.Equal("PC-NEW", Assert.Single(stored!.NotInSnipeHosts!).Hostname);
        }
    }

    [Fact]
    public async Task AMatchedPcsNewModel_IsCreatedOnce_WithTheChassisCategory_AndTheManufacturerCreatedWhenMissing()
    {
        // A model change on an existing PC (new RAM or disk) still creates its model: this is why the category map, tablet
        // patterns and fieldset survive the end of PC creates.
        _snipe.Models.Clear();
        _snipe.Manufacturers.Clear();
        await AddHost("PC-A", "SERIAL0098");
        await AddHost("PC-B", "SERIAL0099");
        foreach (var (id, name, serial) in new[] { (101, "PC-A", "SERIAL0098"), (102, "PC-B", "SERIAL0099") })
        {
            UpToDate(id, name, serial);
            _snipe.Assets[id] = _snipe.Assets[id] with { ModelId = 49, ModelName = "HP ProBook 440 G9 i5/8/512" };
        }

        await AllowOnce();

        var report = await Run();

        var model = Assert.Single(_snipe.CreatedModels);
        Assert.Equal((ModelName, 12, 3), (model.Name, model.CategoryId, model.FieldsetId));
        Assert.Equal(["HP"], _snipe.CreatedManufacturers);
        Assert.Empty(_snipe.Created);
        Assert.Equal(2, _snipe.Updates.Count);
        Assert.All(_snipe.Updates, u => Assert.Equal(9000 + 1, u.Values["model_id"]));
        Assert.Equal(2, report.Updated);
    }

    [Fact]
    public async Task ARunThatMatchesNoPc_CreatesNothing_AndUnmatchedPcsNeverTripTheBreaker()
    {
        // A wrong address or a token that cannot see the assets looks like this: every PC unmatched. With no PC creates
        // there is nothing to stop; every PC is listed instead.
        for (var i = 1; i <= 3; i++)
        {
            await AddHost($"PC-{i:0000}", $"SERIAL{i:0000}");
        }

        var report = await Run();

        Assert.False(report.Breaker!.Tripped);
        Assert.Equal((0, 0, 3), (report.Breaker.Matched, report.Breaker.Creating, report.Breaker.Hosts));
        Assert.True(report.Succeeded, report.Error);
        Assert.Equal(3, report.NotInSnipe);
        Assert.Empty(_snipe.Created);
        Assert.Empty(report.Plan);

        // Unmatched PCs beside matched ones are not creates either: three in twelve is past a tenth, and nothing trips.
        for (var i = 1; i <= 9; i++)
        {
            await AddHost($"PC-M{i:000}", $"SERIALM{i:000}");
            UpToDate(200 + i, $"PC-M{i:000}", $"SERIALM{i:000}");
        }

        report = await Run();
        Assert.False(report.Breaker!.Tripped);
        Assert.Equal((9, 3), (report.Matched, report.NotInSnipe));
        Assert.Empty(_snipe.Created);
    }

    [Fact]
    public async Task AMonitorCreate_StillTripsTheBreaker_WhenNothingMatched_UntilAllowedOnce()
    {
        // The IP-1136 rule keeps guarding monitors: the only creates left. A PC not in Snipe, in an office, with a new
        // monitor: nothing matched, one create, so the run stops; "Allow this run once" lets the monitor through, and the
        // PC is still only listed.
        await MonitorsOn();
        var host = new Host("PC-0001", "SERIAL0001", "Windows 11 Pro", "192.0.2.10");
        host.RecordHardwareInventory(MonitorInventory, Reported);
        host.RecordPublicIpAddress(OfficeAddress);
        _context.Hosts.Add(host);
        await _context.SaveChangesAsync();

        var report = await Run();

        Assert.True(report.Breaker!.Tripped);
        Assert.Equal((0, 1), (report.Breaker.Matched, report.Breaker.Creating));
        Assert.False(report.Succeeded);
        Assert.Contains("create 1 of", report.Error);
        Assert.Empty(_snipe.Created);
        Assert.Equal(1, report.NotInSnipe);

        await AllowOnce();
        report = await Run();
        Assert.True(report.Breaker!.Overridden);
        var created = Assert.Single(_snipe.Created);
        Assert.Equal(MonitorSerial, created["serial"]);
        Assert.Equal(1, report.NotInSnipe);
    }

    [Theory]
    [InlineData(0, 9, 1, 10, false)] // one create in ten in scope: exactly a tenth
    [InlineData(0, 9, 2, 12, true)] // two in twelve: past it
    [InlineData(0, 0, 1, 50, true)] // any create while matching nothing
    [InlineData(0, 0, 0, 50, false)] // nothing matched and nothing created: PCs not in Snipe are not creates
    [InlineData(2, 10, 0, 10, true)] // changes past a tenth of the matched
    public void TheBreakerRule(int changed, int matched, int creating, int inScope, bool trips) =>
        Assert.Equal(trips, SnipeItSync.Trips(changed, matched, creating, inScope));

    [Fact]
    public async Task AFailedRead_DoesNotSpendAllowThisRunOnce()
    {
        await AddHost("PC-NEW", "SERIAL0099");
        await AllowOnce();
        _snipe.ListFailure = new ExternalServiceException("Snipe-IT refused GET hardware (401).");

        await Run();

        Assert.True((await _settings.GetAsync(CancellationToken.None))!.AllowNextRun);
    }

    [Fact]
    public async Task AShortOrFailedRead_FailsTheRun_WithNothingWritten()
    {
        await AddHost("PC-NEW", "SERIAL0099");
        _snipe.ListFailure = new ExternalServiceException("Snipe-IT's hardware list stopped at 500 of 900.");

        var report = await Run();

        Assert.False(report.Succeeded);
        Assert.Contains("stopped at 500 of 900", report.Error);
        Assert.Empty(_snipe.Created);
        Assert.Empty(_snipe.Updates);
    }

    [Fact]
    public async Task OnlyWindowsHostsThatAreNotRemovedAndHaveAnInventory_AreInScope()
    {
        await AddHost("MAC-1", "SERIALMAC1", os: "macOS 15.1");
        await AddHost("PC-NOINV", "SERIAL0002", inventory: null);
        var removed = await AddHost("PC-GONE", "SERIAL0003");
        removed.RequestRemoval();
        await _context.SaveChangesAsync();

        var report = await Run();

        Assert.Equal(0, report.Hosts);
        Assert.Empty(_snipe.Created);
    }

    [Fact]
    public async Task APlaceholderSerial_IsSkipped_RatherThanMatchedOrListed()
    {
        await AddHost("PC-ODD", "To Be Filled By O.E.M.");

        var report = await Run();

        Assert.Empty(_snipe.Created);
        Assert.Equal(0, report.NotInSnipe);
        Assert.Contains("placeholder", Assert.Single(report.Skipped).Reason);
    }

    [Fact]
    public async Task SwitchedOff_ReadsNothing_AndKeepsTheLastReport()
    {
        var settings = (await _settings.GetAsync(CancellationToken.None))!;
        settings.RecordRun(Reported, SnipeItRunReport.Failure(Reported, true, "earlier").ToJson());
        settings.Update(Values(dryRun: true) with { Enabled = false }, SnipeItFacts.Keys);
        await _context.SaveChangesAsync();

        var report = await Run();

        Assert.False(report.Succeeded);
        Assert.Equal(0, _snipe.Reads);
        Assert.Contains("earlier", (await _settings.GetAsync(CancellationToken.None))!.LastRunJson);
    }

    private sealed class FakeSnipe : ISnipeItClient
    {
        private int _nextId = 9000;

        public Dictionary<int, SnipeItAsset> Assets { get; } = new();

        public List<SnipeItItem> Models { get; } = new();

        public List<SnipeItItem> Manufacturers { get; } = new();

        public List<(int Id, IReadOnlyDictionary<string, object> Values)> Updates { get; } = new();

        public List<IReadOnlyDictionary<string, object>> Created { get; } = new();

        public List<(string Name, int CategoryId, int ManufacturerId, int FieldsetId)> CreatedModels { get; } = new();

        public List<string?> CreatedModelNumbers { get; } = new();

        public List<(int AssetId, int LocationId)> Checkouts { get; } = new();

        /// <summary>Answers a checkout with success and keeps nothing, as a Snipe that refused it quietly would.</summary>
        public bool IgnoreCheckouts { get; set; }

        /// <summary>The category each model is in, so an asset created on a model reads back in that category.</summary>
        public Dictionary<int, int> ModelCategories { get; } = new();

        public List<string> CreatedManufacturers { get; } = new();

        /// <summary>Columns this fake Snipe accepts and silently drops.</summary>
        public HashSet<string> Drops { get; } = new();

        public ExternalServiceException? ListFailure { get; set; }

        public int Reads { get; private set; }

        public SnipeItAsset Add(SnipeItAsset asset)
        {
            var copy = asset with { CustomFields = new Dictionary<string, string?>(asset.CustomFields) };
            Assets[asset.Id] = copy;
            return copy;
        }

        public List<SnipeItAsset> Archived { get; } = [];

        public Task<IReadOnlyList<SnipeItAsset>> ListArchivedAssetsAsync(SnipeItConnection connection, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SnipeItAsset>>(Archived.ToList());

        public Task<IReadOnlyList<SnipeItAsset>> ListAssetsAsync(SnipeItConnection connection, CancellationToken cancellationToken)
        {
            Reads++;
            Assert.Equal("snipe-token", connection.Token);
            if (ListFailure is not null)
            {
                throw ListFailure;
            }

            return Task.FromResult<IReadOnlyList<SnipeItAsset>>(Assets.Values.ToList());
        }

        public Task<IReadOnlyList<SnipeItItem>> ListAsync(SnipeItConnection connection, SnipeItList list, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SnipeItItem>>(list switch
            {
                SnipeItList.Models => Models.ToList(),
                SnipeItList.Manufacturers => Manufacturers.ToList(),
                _ => [],
            });

        public Task<IReadOnlyList<SnipeItField>> ListFieldsAsync(SnipeItConnection connection, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SnipeItField>>([]);

        public Task<SnipeItAsset> GetAssetAsync(SnipeItConnection connection, int id, CancellationToken cancellationToken) =>
            Task.FromResult(Assets[id]);

        public Task UpdateAssetAsync(SnipeItConnection connection, int id, IReadOnlyDictionary<string, object> values, CancellationToken cancellationToken)
        {
            Updates.Add((id, values));
            Assets[id] = Apply(Assets[id], values);
            return Task.CompletedTask;
        }

        public Task<int> CreateAssetAsync(SnipeItConnection connection, IReadOnlyDictionary<string, object> values, CancellationToken cancellationToken)
        {
            Created.Add(values);
            var id = _nextId++;
            Assets[id] = Apply(new SnipeItAsset(id, (string)values["serial"], null, values.GetValueOrDefault("asset_tag") as string, null, null,
                new Dictionary<string, string?>()), values);
            return Task.FromResult(id);
        }

        public Task<int> CreateManufacturerAsync(SnipeItConnection connection, string name, CancellationToken cancellationToken)
        {
            CreatedManufacturers.Add(name);
            return Task.FromResult(_nextId++);
        }

        public Task<int> CreateModelAsync(
            SnipeItConnection connection, string name, int categoryId, int manufacturerId, int fieldsetId, CancellationToken cancellationToken,
            string? modelNumber = null)
        {
            CreatedModels.Add((name, categoryId, manufacturerId, fieldsetId));
            CreatedModelNumbers.Add(modelNumber);
            var id = _nextId++;
            Models.Add(new SnipeItItem(id, name));
            ModelCategories[id] = categoryId;
            return Task.FromResult(id);
        }

        public Task CheckoutToLocationAsync(SnipeItConnection connection, int assetId, int locationId, CancellationToken cancellationToken)
        {
            Checkouts.Add((assetId, locationId));
            if (!IgnoreCheckouts)
            {
                Assets[assetId] = Assets[assetId] with { AssignedTo = new SnipeItAssignment("location", locationId, null) };
            }

            return Task.CompletedTask;
        }

        private SnipeItAsset Apply(SnipeItAsset asset, IReadOnlyDictionary<string, object> values)
        {
            var fields = new Dictionary<string, string?>(asset.CustomFields);
            foreach (var (key, value) in values.Where(v => v.Key.StartsWith("_snipeit_", StringComparison.Ordinal) && !Drops.Contains(v.Key)))
            {
                fields[key] = value.ToString();
            }

            var modelId = values.TryGetValue("model_id", out var model) ? (int)model : asset.ModelId;
            return asset with
            {
                Name = values.TryGetValue("name", out var name) ? (string)name : asset.Name,
                AssetTag = values.TryGetValue("asset_tag", out var tag) ? (string)tag : asset.AssetTag,
                ModelId = modelId,
                ModelName = modelId is { } m && Models.FirstOrDefault(x => x.Id == m) is { } known ? known.Name : asset.ModelName,
                CategoryId = modelId is { } c && ModelCategories.TryGetValue(c, out var category) ? category : asset.CategoryId,
                RtdLocationId = values.TryGetValue("rtd_location_id", out var location) ? (int)location : asset.RtdLocationId,
                CustomFields = fields,
            };
        }
    }
}
