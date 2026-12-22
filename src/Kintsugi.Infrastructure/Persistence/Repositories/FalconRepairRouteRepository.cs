using Microsoft.EntityFrameworkCore;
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

    public Task<bool> HasOpenForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        _context.FalconRepairRoutes.Where(FalconRepairRoute.OpenExpression).AnyAsync(r => r.HostId == hostId, cancellationToken);

    /// <summary>Postgres: a transaction holding <c>pg_advisory_xact_lock</c> (or its try form), so a click and the two-minute pass, here or on
    /// another replica, never run at once. Any other provider (the tests' InMemory one) has no such lock and no transaction.</summary>
    public async Task<IFalconRepairRouteLock?> LockAsync(bool wait, CancellationToken cancellationToken)
    {
        if (!_context.Database.IsRelational())
        {
            return new NoLock();
        }

        var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        if (wait)
        {
            await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [LockKey], cancellationToken);
            return new TransactionLock(transaction);
        }

        var got = await _context.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock({0}) AS \"Value\"", LockKey).SingleAsync(cancellationToken);
        if (got)
        {
            return new TransactionLock(transaction);
        }

        await transaction.DisposeAsync();
        return null;
    }

    /// <summary>Arbitrary, and unique to this feature among the server's advisory locks.</summary>
    private const long LockKey = 0x4B494E5453_0001;

    private sealed class NoLock : IFalconRepairRouteLock
    {
        public Task CommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TransactionLock(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction) : IFalconRepairRouteLock
    {
        public Task CommitAsync(CancellationToken cancellationToken) => transaction.CommitAsync(cancellationToken);

        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }

    public Task<FalconRepairRoute?> GetLatestScopeFailureAsync(CancellationToken cancellationToken) =>
        _context.FalconRepairRoutes
            .Where(r => r.LastError != null && r.LastError.Contains(FalconScopeMissingException.Marker))
            .OrderByDescending(r => r.StateChangedAtUtc).FirstOrDefaultAsync(cancellationToken);
}
