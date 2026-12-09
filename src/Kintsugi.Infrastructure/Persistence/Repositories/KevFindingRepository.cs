using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class KevFindingRepository : IKevFindingRepository
{
    private readonly ApplicationDbContext _context;

    public KevFindingRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<HostKevFinding>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.HostKevFindings.ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostKevFinding>> GetAllReadOnlyAsync(CancellationToken cancellationToken) =>
        await _context.HostKevFindings.AsNoTracking().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostKevFinding>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.HostKevFindings.AsNoTracking().Where(f => f.HostId == hostId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<string>> GetOpenKbsAsync(CancellationToken cancellationToken) =>
        await _context.HostKevFindings.AsNoTracking()
            .Where(f => f.State == KevFindingState.Open && f.Kb != null)
            .Select(f => f.Kb!).Distinct().OrderBy(kb => kb).ToListAsync(cancellationToken);

    public async Task AddAsync(HostKevFinding finding, CancellationToken cancellationToken) =>
        await _context.HostKevFindings.AddAsync(finding, cancellationToken);

    public void Remove(HostKevFinding finding) => _context.HostKevFindings.Remove(finding);
}

public class FalconSettingsRepository : IFalconSettingsRepository
{
    private readonly ApplicationDbContext _context;

    public FalconSettingsRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public Task<FalconSettings?> GetAsync(CancellationToken cancellationToken) =>
        _context.FalconSettings.FirstOrDefaultAsync(cancellationToken);

    public async Task AddAsync(FalconSettings settings, CancellationToken cancellationToken) =>
        await _context.FalconSettings.AddAsync(settings, cancellationToken);
}
