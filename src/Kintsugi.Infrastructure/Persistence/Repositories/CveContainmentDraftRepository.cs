using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class CveContainmentDraftRepository : ICveContainmentDraftRepository
{
    private readonly ApplicationDbContext _context;

    public CveContainmentDraftRepository(ApplicationDbContext context) => _context = context;

    public Task<CveContainmentDraft?> GetAsync(string cveId, CancellationToken cancellationToken)
    {
        var id = cveId.ToUpperInvariant();
        return _context.CveContainmentDrafts.FirstOrDefaultAsync(d => d.CveId == id, cancellationToken);
    }

    public async Task<IReadOnlyList<CveContainmentDraft>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.CveContainmentDrafts.AsNoTracking().ToListAsync(cancellationToken);

    public async Task AddAsync(CveContainmentDraft draft, CancellationToken cancellationToken) =>
        await _context.CveContainmentDrafts.AddAsync(draft, cancellationToken);
}
