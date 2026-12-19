using System.Text.Json;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Kintsugi.Tests.Infrastructure;

public partial class KevExposureRepositoryTests
{
    private const string SignedTitle = "Example.Editor";
    private const string PrimaryBuild = "4.0.0.0";

    private static WindowsPackageInventory SignedScan(bool complete, params string[] versions)
    {
        const string family = "example.editor_1111111111111";
        return new(complete, [new(SignedTitle, PrimaryBuild, false, family)], SignedUserCopies:
            versions.Select(v => new WindowsPackageFamily(SignedTitle, v, true, family)).ToArray());
    }

    private static Vulnerability SeedSignedCopies(ApplicationDbContext db, Clock clock, DateTimeOffset first)
    {
        var (host, v) = Seed(db);
        WindowsHost(db, host);
        Assess(db, SignedTitle, PrimaryBuild);
        db.AddRange(new InstalledApplication(host.Id, SignedTitle, PrimaryBuild), Earlier(host, v, first, SignedTitle));
        db.SoftwareInventoryReceipts.Local.Single().Record(clock.Now, true, allUserProfilesScanned: true,
            windowsPackages: SignedScan(true, "1.0.0.0", "2.0.0.0"));
        return v;
    }

    [Theory]
    [InlineData("1.0.0.0", "2.0.0.0")]
    [InlineData("2.0.0.0", "1.0.0.0")]
    [Trait("Category", "KevPostgreSql")]
    public async Task PartialSignedCopyScanRetainsOnlyTheMissingVersionAsHeld(string current, string missing)
    {
        await using var db = RunPostgreSql ? new ApplicationDbContext(PostgreSqlOptions().Options) : Context();
        if (RunPostgreSql) await db.Database.MigrateAsync();
        var clock = new Clock();
        var first = DateTimeOffset.FromUnixTimeSeconds(clock.Now.AddDays(-4).ToUnixTimeSeconds());
        var v = SeedSignedCopies(db, clock, first);
        var store = await WithApplications(clock, RuleFor(v.CveId, "example:product"));
        var original = Assert.Single((await Refresh(db, clock, store)).Managed());
        Assert.Equal(2, original.Products!.Count);

        // Repeating the partial observation must neither erase nor duplicate the held version.
        for (var i = 0; i < 2; i++)
        {
            (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, allUserProfilesScanned: true,
                windowsPackages: SignedScan(false, current));
            var partial = await Refresh(db, clock, store);
            var visible = Assert.Single(partial.Managed());
            Assert.Equal(first, visible.FoundAt);
            Assert.Equal(current, Assert.Single(visible.Products!).Version);
            var json = (await db.HostKevExposures.SingleAsync()).ProductsJson!;
            var products = JsonSerializer.Deserialize<KevProductEvidence[]>(json)!;
            Assert.Equal(current, Assert.Single(products, p => !p.Held).Version);
            Assert.Equal(missing, Assert.Single(products, p => p.Held).Version);
            Assert.All(products, p => { Assert.True(p.SignedUserCopy); Assert.Null(p.MappingId); });
        }

        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, allUserProfilesScanned: true,
            windowsPackages: SignedScan(true, current));
        var complete = Assert.Single((await Refresh(db, clock, store)).Managed());
        Assert.Equal(current, Assert.Single(complete.Products!).Version);
        var retained = JsonSerializer.Deserialize<KevProductEvidence[]>((await db.HostKevExposures.SingleAsync()).ProductsJson!)!;
        Assert.False(Assert.Single(retained).Held);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);
    }

    [PostgreSqlFact]
    [Trait("Category", "KevPostgreSql")]
    public async Task OlderServerCannotAdvanceARefreshPastOpenOrHeldSignedCopies()
    {
        await using var db = new ApplicationDbContext(PostgreSqlOptions().Options);
        await db.Database.MigrateAsync();
        var clock = new Clock();
        var first = DateTimeOffset.FromUnixTimeSeconds(clock.Now.AddDays(-4).ToUnixTimeSeconds());
        var v = SeedSignedCopies(db, clock, first);
        var store = await WithApplications(clock, RuleFor(v.CveId, "example:product"));
        var live = await Refresh(db, clock, store);
        Assert.Equal(first, Assert.Single(live.Managed()).FoundAt);
        Assert.Equal(live.Refresh.SyncedAtUtc, live.Refresh.SignedUserCopiesUtc);
        await RejectOldWriter(live.Refresh.SyncedAtUtc);

        // A different product can keep this pair visible while both signed
        // versions are held only in the ledger. The guard still applies.
        var id = (await db.Hosts.SingleAsync()).Id;
        const string sibling = "Example.Other";
        Assess(db, sibling, "1.0.0.0");
        db.Add(new InstalledApplication(id, sibling, "1.0.0.0"));
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, allUserProfilesScanned: true);
        var mixed = await Refresh(db, clock, store);
        Assert.Equal(sibling, Assert.Single(Assert.Single(mixed.Managed()).Products!).Product);
        Assert.Equal(mixed.Refresh.SyncedAtUtc, mixed.Refresh.SignedUserCopiesUtc);
        Assert.Equal(0, mixed.Refresh.Coverage!.HeldFindings);
        await RejectOldWriter(mixed.Refresh.SyncedAtUtc);

        db.Remove(await db.InstalledApplications.SingleAsync(a => a.Name == sibling));
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, allUserProfilesScanned: true);
        var held = await Refresh(db, clock, store);
        Assert.Equal(1, held.Refresh.Coverage!.HeldFindings);
        Assert.Equal(held.Refresh.SyncedAtUtc, held.Refresh.SignedUserCopiesUtc);
        await RejectOldWriter(held.Refresh.SyncedAtUtc);
        const string previous = "20261218210535_InstalledApplicationPublisher";
        var downgrade = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(previous));
        Assert.Contains("signed user copy protection", downgrade.MessageText);
        Assert.Equal(first, (await db.KevDeviceClocks.AsNoTracking().SingleAsync()).FirstSeenUtc);
        // Later migrations can already have been reverted before the signed
        // copy guard rejects its own removal. Restore the current writer's schema.
        await db.Database.MigrateAsync();

        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, allUserProfilesScanned: true,
            windowsPackages: SignedScan(true));
        // The signed versions are gone, but this host still has a pending OS
        // assessment. Absence alone cannot clear the other product on it.
        var unresolved = await Refresh(db, clock, store);
        Assert.Equal(1, unresolved.Refresh.Coverage!.HeldFindings);
        Assert.Equal(first, (await db.KevDeviceClocks.SingleAsync()).FirstSeenUtc);

        // An explicit negative for the sibling completes the proof for this pair.
        db.Add(new InstalledApplication(id, sibling, PrimaryBuild));
        (await db.SoftwareInventoryReceipts.SingleAsync()).Record(clock.Now, true, allUserProfilesScanned: true,
            windowsPackages: SignedScan(true));
        var closed = await Refresh(db, clock, store);
        Assert.Equal(0, closed.Refresh.Coverage!.HeldFindings);
        Assert.Null(closed.Refresh.SignedUserCopiesUtc);
        Assert.Empty(await db.HostKevExposures.ToListAsync());
        Assert.Empty(await db.KevDeviceClocks.ToListAsync());
        Assert.Equal(1, await AdvanceOldMarker());
        await db.Database.MigrateAsync(previous);
        Assert.Equal(1, await AdvanceOldMarker());
        await db.Database.MigrateAsync();
        Assert.Null((await db.KevExposureRefreshes.AsNoTracking().SingleAsync()).SignedUserCopiesUtc);

        // Simulate the pre-upgrade transaction. It knows the primary version and
        // writes the refresh time without the signed-copy acknowledgement.
        Task<int> AdvanceOldMarker() => db.Database.ExecuteSqlRawAsync("""
            UPDATE patching.kev_exposure_refresh
            SET "SyncedAtUtc" = "SyncedAtUtc" + interval '5 minutes', "Findings" = 0
            """);

        async Task RejectOldWriter(DateTimeOffset at)
        {
            var before = (await db.HostKevExposures.AsNoTracking().SingleAsync()).ProductsJson;
            await using (var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
            {
                Assert.Equal(1, await db.HostKevExposures.ExecuteDeleteAsync());
                Assert.Equal(1, await db.KevDeviceClocks.ExecuteDeleteAsync());
                var error = await Assert.ThrowsAsync<PostgresException>(AdvanceOldMarker);
                Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
                Assert.Equal("CK_kev_refresh_signed_user_copies", error.ConstraintName);
                await tx.RollbackAsync();
            }
            Assert.Equal(at, (await db.KevExposureRefreshes.AsNoTracking().SingleAsync()).SyncedAtUtc);
            Assert.Equal(before, (await db.HostKevExposures.AsNoTracking().SingleAsync()).ProductsJson);
            Assert.Equal(first, (await db.KevDeviceClocks.AsNoTracking().SingleAsync()).FirstSeenUtc);
        }
    }

    [PostgreSqlFact]
    [Trait("Category", "KevPostgreSql")]
    public async Task UpgradingAnExistingSignedLedgerProtectsTheOriginalGeneration()
    {
        await using var db = new ApplicationDbContext(PostgreSqlOptions().Options);
        await db.Database.MigrateAsync("20261218210535_InstalledApplicationPublisher");
        var host = new Host("old", "serial-2");
        await InsertLegacyHost(db, host);
        const string cve = "CVE-2011-0609";
        var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var first = at.AddDays(-4);
        var products = JsonSerializer.Serialize<KevProductEvidence[]>(
            [new(SignedTitle, "2.0.0.0", "nvd-kev", null, null, false, null, null, PerUser: true, SignedUserCopy: true)]);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO patching.host_kev_exposures
                ("Id", "HostId", "Cve", "FirstSeenUtc", "LastSeenUtc", "CreatedAtUtc", "Product", "InstalledVersion", "ProductsJson")
            VALUES (gen_random_uuid(), {host.Id}, {cve}, {first}, {at}, {first}, {SignedTitle}, '2.0.0.0', {products}::jsonb)
            """);
        db.Add(new KevDeviceClock(KevDeviceClock.Key(host.SerialNumber), cve, first, at));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO patching.kev_exposure_refresh ("Id", "SyncedAtUtc", "ValidUntilUtc", "Findings")
            VALUES (1, {at}, {at.AddMinutes(15)}, 1)
            """);
        await db.Database.MigrateAsync();
        var stamp = await db.KevExposureRefreshes.AsNoTracking().SingleAsync();
        Assert.Equal(at, stamp.SyncedAtUtc);
        Assert.Equal(at, stamp.SignedUserCopiesUtc);
        Assert.Equal(first, (await db.KevDeviceClocks.AsNoTracking().SingleAsync()).FirstSeenUtc);
    }
}
