using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class RemediationRepository : IRemediationRepository
{
    private readonly ApplicationDbContext _context;

    public RemediationRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<RemediationTaskState>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.RemediationTaskStates.AsNoTracking().ToListAsync(cancellationToken);

    public Task<RemediationTaskState?> GetByKeyAsync(string key, CancellationToken cancellationToken) =>
        _context.RemediationTaskStates.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);

    public async Task AddAsync(RemediationTaskState state, CancellationToken cancellationToken) =>
        await _context.RemediationTaskStates.AddAsync(state, cancellationToken);

    public void Remove(RemediationTaskState state) => _context.RemediationTaskStates.Remove(state);
}
