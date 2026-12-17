using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class LapsRepository : ILapsRepository
{
    private readonly ApplicationDbContext _context;

    public LapsRepository(ApplicationDbContext context) => _context = context;

    public Task<LapsSettings?> GetSettingsAsync(CancellationToken cancellationToken) =>
        _context.LapsSettings.FirstOrDefaultAsync(cancellationToken);

    public async Task AddSettingsAsync(LapsSettings settings, CancellationToken cancellationToken) =>
        await _context.LapsSettings.AddAsync(settings, cancellationToken);

    public Task<HostLocalAdmin?> GetHostAdminAsync(Guid hostId, CancellationToken cancellationToken) =>
        _context.HostLocalAdmins.FirstOrDefaultAsync(h => h.HostId == hostId, cancellationToken);

    public async Task<IReadOnlyList<HostLocalAdmin>> GetAllHostAdminsAsync(CancellationToken cancellationToken) =>
        await _context.HostLocalAdmins.AsNoTracking().ToListAsync(cancellationToken);

    public async Task AddHostAdminAsync(HostLocalAdmin row, CancellationToken cancellationToken) =>
        await _context.HostLocalAdmins.AddAsync(row, cancellationToken);

    public async Task<IReadOnlyList<LocalAdminPassword>> GetPasswordsForSerialAsync(string serialNumber, CancellationToken cancellationToken) =>
        await _context.LocalAdminPasswords.Where(p => p.SerialNumber == serialNumber).OrderByDescending(p => p.CreatedAtUtc).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<LocalAdminPassword>> GetTrackedPasswordsForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.LocalAdminPasswords.Where(p => p.HostId == hostId).ToListAsync(cancellationToken);

    public Task<LocalAdminPassword?> GetPasswordAsync(Guid id, CancellationToken cancellationToken) =>
        _context.LocalAdminPasswords.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

    public async Task<IReadOnlyList<LocalAdminPassword>> SearchPasswordsAsync(string term, int limit, CancellationToken cancellationToken)
    {
        var upper = term.ToUpperInvariant();
        return await _context.LocalAdminPasswords.AsNoTracking()
            .Where(p => p.SerialNumber.ToUpper().Contains(upper) || p.Hostname.ToUpper().Contains(upper))
            .OrderByDescending(p => p.CreatedAtUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<LocalAdminPassword>> GetExpiredPasswordsAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken) =>
        await _context.LocalAdminPasswords
            .Where(p => (p.HostRemovedUtc != null && p.HostRemovedUtc < cutoffUtc)
                || (p.HostId == null && p.HostRemovedUtc == null && (p.UpdatedAtUtc ?? p.CreatedAtUtc) < cutoffUtc))
            .ToListAsync(cancellationToken);

    public async Task AddRevealAsync(LocalAdminPasswordReveal reveal, CancellationToken cancellationToken) =>
        await _context.LocalAdminPasswordReveals.AddAsync(reveal, cancellationToken);

    public async Task AddPasswordAsync(LocalAdminPassword password, CancellationToken cancellationToken) =>
        await _context.LocalAdminPasswords.AddAsync(password, cancellationToken);

    public void RemovePasswords(IEnumerable<LocalAdminPassword> passwords) => _context.LocalAdminPasswords.RemoveRange(passwords);
}
