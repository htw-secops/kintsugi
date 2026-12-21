using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SnipeIt;
using Kintsugi.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Kintsugi.Tests.Application.SnipeIt;

/// <summary>The coverage snapshot the Snipe-IT sync keeps (IP-1320). Every value is made up.</summary>
public partial class SyncSnipeItAssetsTests
{
    private Task<List<SnipeItAssetSnapshot>> Snapshot() => _context.SnipeItAssets.AsNoTracking().OrderBy(a => a.AssetId).ToListAsync();

    private static SnipeItAsset Asset(int id, string serial, string? statusType = "deployable", bool checkedOut = false, int? category = 12) =>
        new(id, serial, "NAME-" + id, "TAG-" + id, 50, ModelName, new Dictionary<string, string?>(), category,
            AssignedTo: checkedOut ? new SnipeItAssignment("user", 7, "Someone Made-Up") : null, StatusName: "Status " + statusType, StatusType: statusType);

    [Fact]
    public async Task TheSnapshot_HoldsEveryLiveAndArchivedAsset_WithNoPerson_AndASerialOnBothKeepsBothRows()
    {
        _snipe.Add(Asset(101, " serial0001 ", checkedOut: true));
        _snipe.Archived.Add(Asset(201, "SERIAL0001", "archived"));
        _snipe.Archived.Add(Asset(202, "SERIAL0002", "undeployable"));

        await Run();

        var rows = await Snapshot();
        Assert.Equal([101, 201, 202], rows.Select(r => r.AssetId));
        Assert.Equal("SERIAL0001", rows[0].Serial);
        Assert.True(rows[0].CheckedOut);
        Assert.False(rows[0].Archived);
        Assert.Equal("deployable", rows[0].StatusType);
        Assert.True(rows[1].Archived);
        Assert.False(rows[1].CheckedOut);
        Assert.Equal(12, rows[0].CategoryId);
    }

    [Fact]
    public async Task TheSnapshot_IsWrittenOnADryRun_AndWhenTheBreakerTrips_AndTheSyncsPlanIsTheSame()
    {
        await SetDryRun(true);
        for (var i = 1; i <= 5; i++)
        {
            await AddHost($"PC-{i:0000}", $"SERIAL{i:0000}");
            UpToDate(100 + i, $"PC-{i:0000}", $"SERIAL{i:0000}");
        }

        ((Dictionary<string, string?>)_snipe.Assets[101].CustomFields)[RamColumn] = "8 GB";
        var dry = await Run();
        Assert.True(dry.DryRun);
        Assert.Single(dry.Plan);
        Assert.Equal(5, (await Snapshot()).Count);
        Assert.Empty(_snipe.Updates);

        // A real run that the breaker stops: the snapshot is still refreshed, and nothing is written to Snipe.
        await SetDryRun(false);
        _context.SnipeItAssets.RemoveRange(_context.SnipeItAssets);
        await _context.SaveChangesAsync();
        var tripped = await Run();
        Assert.True(tripped.Breaker!.Tripped);
        Assert.Single(tripped.Plan);
        Assert.Equal(dry.Plan.Select(p => (p.Hostname, p.Changes.Count)), tripped.Plan.Select(p => (p.Hostname, p.Changes.Count)));
        Assert.Equal(5, (await Snapshot()).Count);
        Assert.Empty(_snipe.Updates);
    }

    [Fact]
    public async Task AShortList_KeepsTheHeldRows_AndAFailedReadNeverReachesTheSnapshot()
    {
        for (var i = 1; i <= 4; i++)
        {
            _snipe.Add(Asset(100 + i, $"SERIAL000{i}"));
        }

        await Run();
        Assert.Equal(4, (await Snapshot()).Count);

        // One asset where four are held is fewer than half: the held rows stay and the report says so.
        _snipe.Assets.Remove(102);
        _snipe.Assets.Remove(103);
        _snipe.Assets.Remove(104);
        var report = await Run();
        Assert.Equal(4, (await Snapshot()).Count);
        Assert.Contains(report.Warnings, w => w.Contains("fewer than half"));

        // Two of four is not short: the list is replaced.
        _snipe.Add(Asset(105, "SERIAL0005"));
        await Run();
        Assert.Equal([101, 105], (await Snapshot()).Select(r => r.AssetId));

        _snipe.ListFailure = new ExternalServiceException("Snipe-IT answered HTTP 500.");
        await Run();
        Assert.Equal([101, 105], (await Snapshot()).Select(r => r.AssetId));
    }
}
