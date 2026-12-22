using Microsoft.EntityFrameworkCore;
using Moq;
using Npgsql;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.FalconRepair;
using Kintsugi.Application.HostActivity;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>
/// The CrowdStrike repair route's lock and concurrency token against a **real PostgreSQL** (IP-1342 third review). The lock's first version passed every
/// InMemory test and never held: <c>pg_advisory_lock</c> returns void, which read as "not got". InMemory has no advisory locks and no <c>xmin</c>,
/// so only a real server can say. Runs in the same isolated-cluster CI step as the KEV tests (<c>pg_virtualenv</c>, <c>KINTSUGI_TEST_KEV_POSTGRES=1</c>).
/// </summary>
[Trait("Category", "FalconRepairPostgreSql")]
public class FalconRepairRoutePostgreSqlTests
{
    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("KINTSUGI_TEST_KEV_POSTGRES") != "1") Skip = "Runs in the isolated PostgreSQL CI step.";
        }
    }

    private static string NewDatabase() => new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1",
        Port = int.Parse(Environment.GetEnvironmentVariable("PGPORT")!),
        Username = Environment.GetEnvironmentVariable("PGUSER"),
        Password = Environment.GetEnvironmentVariable("PGPASSWORD"),
        // Never the application's own connection string: only the disposable cluster.
        Database = $"falcon_route_test_{Guid.NewGuid():N}",
        Pooling = false,
    }.ConnectionString;

    private static ApplicationDbContext Context(string connectionString) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(connectionString, pg => pg.MigrationsHistoryTable("__ef_migrations_history", "patching")).Options);

    private static async Task<string> Migrated()
    {
        var cs = NewDatabase();
        await using var db = Context(cs);
        await db.Database.MigrateAsync(); // the whole chain, so the route's migrations (xmin included) are proved on Postgres too
        return cs;
    }

    private static async Task<(Host Host, FalconRepairRoute Route)> OneRoute(string cs)
    {
        await using var db = Context(cs);
        var host = new Host("pc-1", "SERIAL-1", "Windows 11 Pro");
        db.Hosts.Add(host);
        var route = FalconRepairRoute.Request(host.Id, "admin@example.com", "0123456789abcdef0123456789abcdef", "7.18.17106.0", DateTimeOffset.UtcNow);
        db.FalconRepairRoutes.Add(route);
        await db.SaveChangesAsync();
        return (host, route);
    }

    [PostgreSqlFact]
    public async Task TheTryLockIsTakenOnceAndFreedOnDispose()
    {
        var cs = await Migrated();
        await using var a = Context(cs);
        await using var b = Context(cs);
        var first = await new FalconRepairRouteRepository(a).LockAsync(wait: false, CancellationToken.None);
        Assert.NotNull(first);
        Assert.Null(await new FalconRepairRouteRepository(b).LockAsync(wait: false, CancellationToken.None));
        await first!.DisposeAsync();
        var again = await new FalconRepairRouteRepository(b).LockAsync(wait: false, CancellationToken.None);
        Assert.NotNull(again);
        await again!.DisposeAsync();
    }

    [PostgreSqlFact]
    public async Task TheWaitingLockReallyHoldsAndTheNextWaiterBlocksUntilItIsReleased()
    {
        var cs = await Migrated();
        await using var a = Context(cs);
        await using var b = Context(cs);
        await using var c = Context(cs);

        var held = await new FalconRepairRouteRepository(a).LockAsync(wait: true, CancellationToken.None);
        Assert.NotNull(held); // the first version returned null here and let go of the lock it had just taken
        Assert.Null(await new FalconRepairRouteRepository(b).LockAsync(wait: false, CancellationToken.None));

        var waiter = new FalconRepairRouteRepository(c).LockAsync(wait: true, CancellationToken.None);
        await Task.Delay(1500);
        Assert.False(waiter.IsCompleted, "a second click waits while the first holds the lock");

        await held!.DisposeAsync();
        var second = await waiter.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(second);
        Assert.Null(await new FalconRepairRouteRepository(b).LockAsync(wait: false, CancellationToken.None));
        await second!.DisposeAsync();
    }

    [PostgreSqlFact]
    public async Task ASavedCancelCannotBeOverwrittenByAStalePass()
    {
        var cs = await Migrated();
        var (_, route) = await OneRoute(cs);
        await using var pass = Context(cs);
        await using var admin = Context(cs);

        var seenByPass = await pass.FalconRepairRoutes.SingleAsync(r => r.Id == route.Id);
        var seenByAdmin = await admin.FalconRepairRoutes.SingleAsync(r => r.Id == route.Id);
        seenByAdmin.Fail("Cancelled by an administrator.", DateTimeOffset.UtcNow);
        await admin.SaveChangesAsync();

        seenByPass.RecordObjects("group-1", "policy-1"); // the pass, still holding the old row
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => pass.SaveChangesAsync());

        await using var check = Context(cs);
        var stored = await check.FalconRepairRoutes.SingleAsync(r => r.Id == route.Id);
        Assert.Equal(FalconRepairRouteState.Failed, stored.State);
        Assert.Null(stored.GroupId);
    }

    [PostgreSqlFact]
    public async Task APassThatMeetsACancelMidwayReloadsDecidesAgainAndCleansUpWhatItHadMade()
    {
        var cs = await Migrated();
        var (host, route) = await OneRoute(cs);
        await using (var seed = Context(cs))
        {
            var agent = HostSecurityAgent.Create(host.Id, "crowdstrike_falcon", DateTimeOffset.UtcNow);
            agent.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", "0123456789abcdef0123456789abcdef", true, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
            seed.HostSecurityAgents.Add(agent);
            await seed.SaveChangesAsync();
        }

        var falcon = new Mock<IFalconRepairRouteClient>();
        falcon.Setup(f => f.CreateStaticHostGroupAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("group-1");
        falcon.Setup(f => f.CreateUninstallProtectionOffPolicyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("policy-1");
        // An administrator cancels while the pass is in Falcon, after the ids were saved and before the pass moves the route on.
        falcon.Setup(f => f.AssignGroupToPolicyAsync("policy-1", "group-1", It.IsAny<CancellationToken>())).Returns(async () =>
        {
            // Saved straight, not through the cancel command: that one correctly waits for the pass's lock, which would wait on this call for ever.
            await using var admin = Context(cs);
            var open = await admin.FalconRepairRoutes.SingleAsync(r => r.Id == route.Id);
            open.Fail("Cancelled by sara@example.com.", DateTimeOffset.UtcNow);
            await admin.SaveChangesAsync();
        });

        await using var db = Context(cs);
        var handler = new AdvanceFalconRepairRoutesCommandHandler(
            new FalconRepairRouteRepository(db), falcon.Object, new HostRepository(db), new LogCollectionRepository(db), new SecurityAgentInstallRepository(db),
            new HostEventRecorder(new HostEventRepository(db)), Mock.Of<IDeviceInvestigationRepository>(), Mock.Of<IChatWebhookClient>(), db, TimeProvider.System,
            new SecurityAgentRepository(db));
        await handler.Handle(new AdvanceFalconRepairRoutesCommand(), CancellationToken.None);

        await using var check = Context(cs);
        var stored = await check.FalconRepairRoutes.SingleAsync(r => r.Id == route.Id);
        Assert.Equal(FalconRepairRouteState.Failed, stored.State); // the cancel stands: the pass did not move it on to Unprotected
        Assert.Contains("Cancelled by sara@example.com", stored.LastError);
        Assert.Equal(("group-1", "policy-1"), (stored.GroupId, stored.PolicyId));
        Assert.True(stored.CleanupDone, "the retried pass cleaned up the objects it had made");
        falcon.Verify(f => f.DeletePolicyAsync("policy-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        falcon.Verify(f => f.DeleteHostGroupAsync("group-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [PostgreSqlFact]
    public async Task FalconIdsSavedStraightAfterACreateSurviveALateFailureInTheSamePass()
    {
        var cs = await Migrated();
        var (host, route) = await OneRoute(cs);
        await using (var seed = Context(cs))
        {
            var agent = HostSecurityAgent.Create(host.Id, "crowdstrike_falcon", DateTimeOffset.UtcNow);
            agent.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", "0123456789abcdef0123456789abcdef", true, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
            seed.HostSecurityAgents.Add(agent);
            await seed.SaveChangesAsync();
        }

        var falcon = new Mock<IFalconRepairRouteClient>();
        falcon.Setup(f => f.CreateStaticHostGroupAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("group-1");
        falcon.Setup(f => f.CreateUninstallProtectionOffPolicyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("policy-1");
        falcon.Setup(f => f.SetPolicyFirstInPrecedenceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("the read-back timed out"));

        await using var db = Context(cs);
        var handler = new AdvanceFalconRepairRoutesCommandHandler(
            new FalconRepairRouteRepository(db), falcon.Object, new HostRepository(db), new LogCollectionRepository(db), new SecurityAgentInstallRepository(db),
            new HostEventRecorder(new HostEventRepository(db)), Mock.Of<IDeviceInvestigationRepository>(), Mock.Of<IChatWebhookClient>(), db, TimeProvider.System,
            new SecurityAgentRepository(db));
        await handler.Handle(new AdvanceFalconRepairRoutesCommand(), CancellationToken.None);

        await using var check = Context(cs);
        var stored = await check.FalconRepairRoutes.SingleAsync(r => r.Id == route.Id);
        Assert.Equal(("group-1", "policy-1"), (stored.GroupId, stored.PolicyId)); // committed, not rolled back with the pass
    }
}
