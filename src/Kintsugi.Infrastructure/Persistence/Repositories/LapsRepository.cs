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

    public async Task<IReadOnlyList<LocalAdminPassword>> GetPasswordsAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.LocalAdminPasswords.Where(p => p.HostId == hostId).OrderByDescending(p => p.CreatedAtUtc).ToListAsync(cancellationToken);

    public async Task AddPasswordAsync(LocalAdminPassword password, CancellationToken cancellationToken) =>
        await _context.LocalAdminPasswords.AddAsync(password, cancellationToken);

    public void RemovePasswords(IEnumerable<LocalAdminPassword> passwords) => _context.LocalAdminPasswords.RemoveRange(passwords);
}
