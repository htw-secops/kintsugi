using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SnipeIt;
using Kintsugi.Application.SnipeIt.Commands.SyncSnipeItAssets;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Application.SnipeIt;

/// <summary>
/// The monitor half of the Snipe-IT sync (IP-1137), over the same fakes as the PC half. Every address, id, serial and
/// name is made up (documentation ranges and invented ids): the repo is public.
/// </summary>
public partial class SyncSnipeItAssetsTests
{
    private const int MonitorCategory = 40;
    private const int MonitorFieldset = 41;
    private const int MonitorStatus = 42;
    private const string UserColumn = "_snipeit_monitor_user_906";
    private const string OfficeAddress = "203.0.113.10";
    private const string MonitorModel = "View 27 27inch 2560x1440";
    private const string MonitorSerial = "MONSER001";
    private const string MonitorTag = "MON-MONSER001";

    private const string MonitorInventory = """
        {"machine":{"manufacturer":"HP","model":"HP ProBook 440 G9","memoryBytes":17179869184,"cpu":"12th Gen Intel(R) Core(TM) i5-1235U",
         "systemDiskBytes":512110190592,"batteryPresent":true,"domainJoined":false,"diskSerials":["DISK-0001"]},
         "cellular":{"simStatus":"installed","carrier":"Example Mobile"},
         "monitors":[{"manufacturerCode":"ABC","model":"View 27","serial":"MONSER001","diagonalInches":27,"widthPixels":2560,"heightPixels":1440}]}
        """;

    private static SnipeItSettingsValues MonitorValues(bool dryRun) => Values(dryRun) with
    {
        MonitorCategoryId = MonitorCategory,
        MonitorFieldsetId = MonitorFieldset,
        MonitorStatusId = MonitorStatus,
        MonitorTagPrefix = "MON",
        MonitorUserColumn = UserColumn,
        OfficeNetworks =
        [
            new SnipeItOfficeNetwork("192.0.2.0/24", 71, "Office A"),
            new SnipeItOfficeNetwork("192.0.2.128/25", 72, "Office A upstairs"),
            new SnipeItOfficeNetwork("198.51.100.0/24", 73),
        ],
    };

    private async Task MonitorsOn(bool dryRun = false, bool officeAddresses = true)
    {
        var settings = (await _settings.GetAsync(CancellationToken.None))!;
        settings.Update(MonitorValues(dryRun), SnipeItFacts.Keys);
        if (officeAddresses)
        {
            await new PrinterRepository(_context).AddSettingsAsync(PrinterSettings.Create([OfficeAddress]), CancellationToken.None);
        }

        await _context.SaveChangesAsync();
    }

    /// <summary>A PC that is up to date in Snipe, so whatever a run writes is the monitor's.</summary>
    private async Task<Host> OfficePc(string publicAddress = OfficeAddress, string inventory = MonitorInventory, string lanAddress = "192.0.2.10")
    {
        var host = new Host("PC-0001", "SERIAL0001", "Windows 11 Pro", lanAddress);
        host.RecordHardwareInventory(inventory, Reported);
        host.RecordPublicIpAddress(publicAddress);
        host.RecordLoggedInUser("person.one");
        _context.Hosts.Add(host);
        await _context.SaveChangesAsync();
        UpToDate(101, "PC-0001", "SERIAL0001");
        return host;
    }

    private SnipeItAsset Monitor(
        int id = 501, string name = "OLD", string tag = "OLD-TAG", int category = MonitorCategory, int? location = 99,
        SnipeItAssignment? assigned = null, string serial = MonitorSerial, string? user = "someone.else")
    {
        _snipe.Models.Add(new SnipeItItem(60, MonitorModel));
        return _snipe.Add(new SnipeItAsset(id, serial, name, tag, 60, MonitorModel,
            new Dictionary<string, string?> { [UserColumn] = user }, category, location, assigned));
    }

    [Fact]
    public async Task AMonitorOfAPcInAnOffice_IsCreated_UnderItsOwnMakerAndModel_AndCheckedOutToThatOffice()
    {
        await MonitorsOn();
        await OfficePc();
        await AllowOnce();

        var report = await Run();

        Assert.Equal(["ABC"], _snipe.CreatedManufacturers);
        var model = Assert.Single(_snipe.CreatedModels);
        Assert.Equal((MonitorModel, MonitorCategory, MonitorFieldset), (model.Name, model.CategoryId, model.FieldsetId));
        Assert.Equal(["View 27"], _snipe.CreatedModelNumbers);

        var created = Assert.Single(_snipe.Created);
        Assert.Equal(MonitorTag, created["name"]);
        Assert.Equal(MonitorTag, created["asset_tag"]);
        Assert.Equal(MonitorSerial, created["serial"]);
        Assert.Equal(MonitorStatus, created["status_id"]);
        Assert.Equal(71, created["rtd_location_id"]);
        Assert.Equal("person.one", created[UserColumn]);

        var (asset, location) = Assert.Single(_snipe.Checkouts);
        Assert.Equal(71, location);
        Assert.Equal(_snipe.Assets.Single(a => a.Value.Serial == MonitorSerial).Key, asset);
        Assert.True(report.Succeeded, report.Error);
        Assert.Empty(report.Failures);
        Assert.Equal((1, 1, 1, 1, 0), (report.Monitors!.HostsInOffice, report.Monitors.Monitors, report.Monitors.Created, report.Monitors.CheckedOut, report.Failed));
        Assert.Equal(0, report.NotInSnipe);
    }

    [Fact]
    public async Task AKnownMonitor_GetsItsNameTagDefaultLocationAndUser_AndIsCheckedOutWhenNotCheckedOut()
    {
        await MonitorsOn();
        await OfficePc();
        Monitor();
        await AllowOnce();

        var report = await Run();

        var (id, written) = Assert.Single(_snipe.Updates);
        Assert.Equal(501, id);
        Assert.Equal(new object[] { MonitorTag, MonitorTag, 71, "person.one" },
            new[] { written["name"], written["asset_tag"], written["rtd_location_id"], written[UserColumn] });
        Assert.DoesNotContain("status_id", written.Keys);
        Assert.DoesNotContain("model_id", written.Keys);
        Assert.Equal([(501, 71)], _snipe.Checkouts);
        Assert.Empty(_snipe.Created);
        Assert.True(report.Succeeded, report.Error);
        Assert.Empty(report.Failures);
        Assert.Equal((1, 1, 1), (report.Monitors!.Matched, report.Monitors.Updated, report.Monitors.CheckedOut));
    }

    [Fact]
    public async Task AMonitorAlreadyThere_IsLeftAlone()
    {
        await MonitorsOn();
        await OfficePc();
        Monitor(name: MonitorTag, tag: MonitorTag, location: 71, assigned: new SnipeItAssignment("location", 71, "Office A"), user: "person.one");

        var report = await Run();

        Assert.Empty(_snipe.Updates);
        Assert.Empty(_snipe.Checkouts);
        Assert.Equal((1, 1), (report.Monitors!.Matched, report.Monitors.Unchanged));
        Assert.True(report.Succeeded, report.Error);
    }

    [Fact]
    public async Task AMonitorCheckedOutToSomethingElse_IsNotMoved_ButReported()
    {
        // Moving it would need a check-in first, which the sync never does.
        await MonitorsOn();
        await OfficePc();
        Monitor(name: MonitorTag, tag: MonitorTag, location: 71, assigned: new SnipeItAssignment("user", 8, "A Person"), user: "person.one");

        var report = await Run();

        Assert.Empty(_snipe.Checkouts);
        Assert.Empty(_snipe.Updates);
        Assert.Contains(report.Warnings, w => w.Contains(MonitorSerial) && w.Contains("check it in"));
    }

    [Fact]
    public async Task ASerialOnAnAssetInAnotherCategory_IsSkippedAndReported_NeverOverwritten()
    {
        await MonitorsOn();
        await OfficePc();
        Monitor(id: 777, name: "SOME-PC", tag: "PC-TAG", category: 12, assigned: null);
        await AllowOnce();

        var report = await Run();

        Assert.DoesNotContain(_snipe.Updates, u => u.Id == 777);
        Assert.DoesNotContain(_snipe.Checkouts, c => c.AssetId == 777);
        Assert.Empty(_snipe.Created);
        var skip = Assert.Single(report.Skipped, s => s.Kind == SnipeItSync.MonitorKind);
        Assert.Equal(MonitorSerial, skip.Serial);
        Assert.Contains("another category", skip.Reason);
        Assert.Contains("777", skip.Reason);
    }

    [Fact]
    public async Task AnAmbiguousMonitorSerial_IsSkipped()
    {
        await MonitorsOn();
        await OfficePc();
        Monitor(id: 501);
        _snipe.Add(_snipe.Assets[501] with { Id = 502 });

        var report = await Run();

        Assert.Empty(_snipe.Updates);
        Assert.Empty(_snipe.Checkouts);
        Assert.Contains(report.Skipped, s => s.Kind == SnipeItSync.MonitorKind && s.Reason.StartsWith("Ambiguous"));
    }

    [Theory]
    [InlineData("198.51.100.99")] // at home: not an office internet address
    [InlineData(null)] // never seen from anywhere yet
    public async Task APcNotInAnOffice_LeavesItsMonitorsAlone(string? publicAddress)
    {
        await MonitorsOn();
        var host = await OfficePc(publicAddress ?? OfficeAddress);
        if (publicAddress is null)
        {
            // There is no way to clear it on the entity, so a new host stands in for one never seen.
            _context.Hosts.Remove(host);
            var fresh = new Host("PC-0001", "SERIAL0001", "Windows 11 Pro", "192.0.2.10");
            fresh.RecordHardwareInventory(MonitorInventory, Reported);
            _context.Hosts.Add(fresh);
            await _context.SaveChangesAsync();
        }

        Monitor(location: 99, assigned: null);
        await AllowOnce();

        var report = await Run();

        Assert.Empty(_snipe.Updates);
        Assert.Empty(_snipe.Created);
        Assert.Empty(_snipe.Checkouts);
        Assert.Equal((0, 1, 0), (report.Monitors!.HostsInOffice, report.Monitors.HostsNotInOffice, report.Monitors.Monitors));
    }

    [Fact]
    public async Task NoOfficeAddressesSaved_MeansNoPcIsInAnOffice()
    {
        // The opposite of printers, where an empty list means no check: a monitor at the wrong office is wrong data.
        await MonitorsOn(officeAddresses: false);
        await OfficePc();
        await AllowOnce();

        var report = await Run();

        Assert.Empty(_snipe.Created);
        Assert.Empty(_snipe.Checkouts);
        Assert.Contains("No office internet addresses", report.Monitors!.Note);
    }

    [Fact]
    public async Task AnInventoryWithoutItsMonitorList_ChecksNothingInAndClearsNothing()
    {
        // The reviewer's rule from IP-1135: a part the agent failed to read is unknown, never "removed".
        await MonitorsOn();
        await OfficePc(inventory: FullInventory);
        Monitor(name: MonitorTag, tag: MonitorTag, location: 71, assigned: new SnipeItAssignment("location", 71, null), user: "person.one");
        await AllowOnce();

        var report = await Run();

        Assert.Empty(_snipe.Updates);
        Assert.Empty(_snipe.Checkouts);
        Assert.Equal(0, report.Monitors!.Monitors);
        Assert.Equal("person.one", _snipe.Assets[501].CustomFields[UserColumn]);
    }

    [Fact]
    public async Task AMonitorWhoseSizeWasNotRead_KeepsItsModel_AndIsNotCreated()
    {
        const string unread = """
            {"monitors":[{"manufacturerCode":"ABC","model":"View 27","serial":"MONSER001"},
                         {"manufacturerCode":"ABC","model":"View 24","serial":"MONSER002"}]}
            """;
        await MonitorsOn();
        await OfficePc(inventory: unread);
        Monitor(name: MonitorTag, tag: MonitorTag, location: 71, assigned: new SnipeItAssignment("location", 71, null), user: "person.one");

        var report = await Run();

        Assert.Empty(_snipe.Created);
        Assert.DoesNotContain(_snipe.Updates, u => u.Values.ContainsKey("model_id"));
        Assert.Contains(report.Skipped, s => s.Serial == "MONSER002" && s.Reason.Contains("size or resolution"));
    }

    [Fact]
    public async Task ADryRun_PlansTheMonitorsAndWritesNothing()
    {
        await MonitorsOn(dryRun: true);
        await OfficePc();
        Monitor(id: 501, serial: "MONSER009");
        var inventory = MonitorInventory.Replace("\"monitors\":[",
            "\"monitors\":[{\"manufacturerCode\":\"ABC\",\"model\":\"View 27\",\"serial\":\"MONSER009\",\"diagonalInches\":27,\"widthPixels\":2560,\"heightPixels\":1440},");
        var host = _context.Hosts.Single();
        host.RecordHardwareInventory(inventory, Reported);
        await _context.SaveChangesAsync();

        var report = await Run();

        Assert.True(report.DryRun);
        Assert.Empty(_snipe.Updates);
        Assert.Empty(_snipe.Created);
        Assert.Empty(_snipe.Checkouts);
        Assert.Empty(_snipe.CreatedModels);
        Assert.Empty(_snipe.CreatedManufacturers);
        var planned = report.Plan.Where(p => p.Kind == SnipeItSync.MonitorKind).ToList();
        Assert.Equal(["create", "update"], planned.Select(p => p.Action).Order());
        Assert.Contains(planned.Single(p => p.Action == "update").Changes, c => c.Field == "Checked out to" && c.New == "location 71");
        Assert.Equal((1, 1, 2), (report.Monitors!.Created, report.Monitors.Updated, report.Monitors.CheckedOut));
    }

    [Fact]
    public async Task MonitorChanges_CountTowardTheBreaker()
    {
        await MonitorsOn();
        await OfficePc();
        Monitor();

        var report = await Run();

        Assert.False(report.Succeeded);
        Assert.True(report.Breaker!.Tripped);
        Assert.Equal((1, 2), (report.Breaker.Changed, report.Breaker.Matched));
        Assert.Empty(_snipe.Updates);
        Assert.Empty(_snipe.Checkouts);
    }

    [Fact]
    public async Task ACheckoutSnipeDidNotKeep_IsAFailure()
    {
        await MonitorsOn();
        await OfficePc();
        Monitor(name: MonitorTag, tag: MonitorTag, location: 71, user: "person.one");
        _snipe.IgnoreCheckouts = true;
        await AllowOnce();

        var report = await Run();

        Assert.Equal(1, report.Failed);
        Assert.Contains(report.Failures, f => f.Contains("not checked out to location 71"));
    }

    [Fact]
    public async Task TheMonitorLeftAloneWhenMonitorsAreNotConfigured()
    {
        await OfficePc();
        await new PrinterRepository(_context).AddSettingsAsync(PrinterSettings.Create([OfficeAddress]), CancellationToken.None);
        await _context.SaveChangesAsync();
        await AllowOnce();

        var report = await Run();

        Assert.Empty(_snipe.Created);
        Assert.Empty(_snipe.Checkouts);
        Assert.Contains("not synced", report.Monitors!.Note);
    }
}
