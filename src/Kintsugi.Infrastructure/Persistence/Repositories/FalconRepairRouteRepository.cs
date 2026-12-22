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
            .Where(r => r.State != FalconRepairRouteState.CleanedUp && !(r.State == FalconRepairRouteState.Failed && r.CleanupDone))
            .OrderBy(r => r.RequestedAtUtc).ToListAsync(cancellationToken);

    public Task<FalconRepairRoute?> GetLatestForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        _context.FalconRepairRoutes.Where(r => r.HostId == hostId).OrderByDescending(r => r.RequestedAtUtc).FirstOrDefaultAsync(cancellationToken);

    public Task<FalconRepairRoute?> GetLatestScopeFailureAsync(CancellationToken cancellationToken) =>
        _context.FalconRepairRoutes
            .Where(r => r.LastError != null && r.LastError.Contains(FalconScopeMissingException.Marker))
            .OrderByDescending(r => r.StateChangedAtUtc).FirstOrDefaultAsync(cancellationToken);
}
