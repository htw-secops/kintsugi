using Microsoft.EntityFrameworkCore;
using Npgsql;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.FalconRepair;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class FalconRepairRouteRepository : IFalconRepairRouteRepository
{
    private readonly ApplicationDbContext _context;

    public FalconRepairRouteRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task AddAsync(FalconRepairRoute route, CancellationToken cancellationToken) =>
        await _context.FalconRepairRoutes.AddAsync(route, cancellationToken);

    public Task<FalconRepairRoute?> GetByIdAsync(Guid id, CancellationToken cancellationToken) =>
        _context.FalconRepairRoutes.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    // Open is "not CleanedUp, and not a failed one whose clean-up is done": the same rule as FalconRepairRoute.IsOpen, written so the database can run it.
    public async Task<IReadOnlyList<FalconRepairRoute>> GetOpenAsync(CancellationToken cancellationToken) =>
        await _context.FalconRepairRoutes
            .Where(FalconRepairRoute.OpenExpression)
            .OrderBy(r => r.RequestedAtUtc).ToListAsync(cancellationToken);

    public Task<FalconRepairRoute?> GetLatestForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        _context.FalconRepairRoutes.Where(r => r.HostId == hostId).OrderByDescending(r => r.RequestedAtUtc).FirstOrDefaultAsync(cancellationToken);

    public Task<bool> SaveGroupIdAsync(FalconRepairRoute route, string groupId, CancellationToken cancellationToken) =>
        SaveIdAsync(route, groupId, group: true, cancellationToken);

    public Task<bool> SavePolicyIdAsync(FalconRepairRoute route, string policyId, CancellationToken cancellationToken) =>
        SaveIdAsync(route, policyId, group: false, cancellationToken);

    /// <summary>
    /// A single conditional UPDATE: no concurrency token is checked, so nothing can make it fail and lose the id, and <c>... IS NULL</c> means it only ever
    /// fills an empty column. It bumps xmin, so the entity is reloaded and the pass carries on from what the row now says. InMemory has no ExecuteUpdate:
    /// the tests' provider sets the id on the tracked row and saves it.
    /// </summary>
    private async Task<bool> SaveIdAsync(FalconRepairRoute route, string id, bool group, CancellationToken cancellationToken)
    {
        if (!_context.Database.IsRelational())
        {
            var set = group ? route.GroupId is null : route.PolicyId is null;
            if (set)
            {
                route.RecordObjects(group ? id : null, group ? null : id);
                await _context.SaveChangesAsync(cancellationToken);
            }

            return set;
        }

        var rows = group
            ? await _context.FalconRepairRoutes.Where(r => r.Id == route.Id && r.GroupId == null).ExecuteUpdateAsync(u => u.SetProperty(r => r.GroupId, id), cancellationToken)
            : await _context.FalconRepairRoutes.Where(r => r.Id == route.Id && r.PolicyId == null).ExecuteUpdateAsync(u => u.SetProperty(r => r.PolicyId, id), cancellationToken);
        await _context.Entry(route).ReloadAsync(cancellationToken);
        return rows > 0;
    }

    public void DiscardUnsavedChanges() => _context.ChangeTracker.Clear();

    public Task<bool> HasOpenForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        _context.FalconRepairRoutes.Where(FalconRepairRoute.OpenExpression).AnyAsync(r => r.HostId == hostId, cancellationToken);

    /// <summary>
    /// Postgres: a **session** advisory lock (<c>pg_try_advisory_lock</c>, or the waiting form) on a connection of its own, so a click and the
    /// two-minute pass, here or on another replica, never run at once. It is deliberately not a transaction lock: that made a whole pass one
    /// transaction, so a failure late in it rolled back the Falcon ids saved straight after each create, and the objects they named could
    /// never be deleted (IP-1342 re-review). Here every <c>SaveChanges</c> commits as it happens. The lock's connection is not pooled, so
    /// closing it ends the session and frees the lock even if the unlock fails. Any other provider (the tests' InMemory one) has no lock.
    /// </summary>
    public async Task<IFalconRepairRouteLock?> LockAsync(bool wait, CancellationToken cancellationToken)
    {
        if (!_context.Database.IsRelational() || _context.Database.GetConnectionString() is not { } connectionString)
        {
            return new NoLock();
        }

        // TCP keepalive: a half-dead connection is noticed in about a minute, not after the operating system's two hours. If it drops mid-pass
        // Postgres frees the lock while the pass goes on over EF's own connection, so the sooner that is seen the better (IP-1342 third review).
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false, CommandTimeout = 120, TcpKeepAlive = true, TcpKeepAliveTime = 30, TcpKeepAliveInterval = 10,
        };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.Parameters.AddWithValue("key", LockKey);
            bool got;
            if (wait)
            {
                // pg_advisory_lock returns void, so it is run, not read: reading its result as a scalar is null, which the first version took for
                // "not got" and let go of the lock it had just taken (IP-1342 third review). It blocks until the lock is free.
                command.CommandText = "SELECT pg_advisory_lock(@key)";
                await command.ExecuteNonQueryAsync(cancellationToken);
                got = true;
            }
            else
            {
                command.CommandText = "SELECT pg_try_advisory_lock(@key)";
                got = await command.ExecuteScalarAsync(cancellationToken) is true;
            }

            if (!got)
            {
                await connection.DisposeAsync();
                return null;
            }

            return new SessionLock(connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Arbitrary, and unique to this feature among the server's advisory locks.</summary>
    private const long LockKey = 0x4B494E5453_0001;

    private sealed class NoLock : IFalconRepairRouteLock
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SessionLock(NpgsqlConnection connection) : IFalconRepairRouteLock
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT pg_advisory_unlock(@key)";
                command.Parameters.AddWithValue("key", LockKey);
                await command.ExecuteScalarAsync();
            }
            catch
            {
                // The connection is not pooled: closing it below ends the session, which frees the lock.
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }

    public Task<FalconRepairRoute?> GetLatestScopeFailureAsync(CancellationToken cancellationToken) =>
        _context.FalconRepairRoutes
            .Where(r => r.LastError != null && r.LastError.Contains(FalconScopeMissingException.Marker))
            .OrderByDescending(r => r.StateChangedAtUtc).FirstOrDefaultAsync(cancellationToken);
}
