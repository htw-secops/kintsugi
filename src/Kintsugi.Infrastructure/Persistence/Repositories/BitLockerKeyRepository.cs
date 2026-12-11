using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class BitLockerKeyRepository : IBitLockerKeyRepository
{
    private readonly ApplicationDbContext _context;

    public BitLockerKeyRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<BitLockerRecoveryKey>> GetForSerialAsync(string serialNumber, CancellationToken cancellationToken) =>
        await _context.BitLockerRecoveryKeys.Where(k => k.SerialNumber == serialNumber).ToListAsync(cancellationToken);

    public Task<BitLockerRecoveryKey?> GetByIdAsync(Guid id, CancellationToken cancellationToken) =>
        _context.BitLockerRecoveryKeys.FirstOrDefaultAsync(k => k.Id == id, cancellationToken);

    public async Task<IReadOnlyList<BitLockerRecoveryKey>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.BitLockerRecoveryKeys.AsNoTracking().Where(k => k.HostId == hostId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<BitLockerRecoveryKey>> GetTrackedForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.BitLockerRecoveryKeys.Where(k => k.HostId == hostId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<BitLockerRecoveryKey>> SearchAsync(string term, int limit, CancellationToken cancellationToken)
    {
        // Protector IDs are stored upper-cased with their brace, and the recovery screen shows the ID without it.
        var upper = term.ToUpperInvariant();
        var asId = upper.StartsWith('{') ? upper : "{" + upper;
        return await _context.BitLockerRecoveryKeys.AsNoTracking()
            .Where(k => k.ProtectorId.StartsWith(asId) || k.SerialNumber.ToUpper().Contains(upper) || k.Hostname.ToUpper().Contains(upper))
            .OrderByDescending(k => k.LastSeenUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlySet<Guid>> GetHostIdsWithCurrentKeyAsync(CancellationToken cancellationToken) =>
        (await _context.BitLockerRecoveryKeys.AsNoTracking()
            .Where(k => k.HostId != null && k.SupersededUtc == null)
            .Select(k => k.HostId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken))
        .ToHashSet();

    public async Task<IReadOnlyList<BitLockerRecoveryKey>> GetExpiredAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken) =>
        await _context.BitLockerRecoveryKeys
            .Where(k => (k.SupersededUtc != null && k.SupersededUtc < cutoffUtc) || (k.HostRemovedUtc != null && k.HostRemovedUtc < cutoffUtc))
            .ToListAsync(cancellationToken);

    public async Task AddAsync(BitLockerRecoveryKey key, CancellationToken cancellationToken) =>
        await _context.BitLockerRecoveryKeys.AddAsync(key, cancellationToken);

    public void Remove(BitLockerRecoveryKey key) => _context.BitLockerRecoveryKeys.Remove(key);

    public async Task AddRevealAsync(BitLockerKeyReveal reveal, CancellationToken cancellationToken) =>
        await _context.BitLockerKeyReveals.AddAsync(reveal, cancellationToken);
}
