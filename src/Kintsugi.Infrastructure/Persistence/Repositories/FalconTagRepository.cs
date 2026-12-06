using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class FalconTagRepository : IFalconTagRepository
{
    private readonly ApplicationDbContext _context;

    public FalconTagRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public Task<FalconTagPolicy?> GetPolicyAsync(CancellationToken cancellationToken) =>
        _context.FalconTagPolicies.FirstOrDefaultAsync(cancellationToken);

    public async Task AddPolicyAsync(FalconTagPolicy policy, CancellationToken cancellationToken) =>
        await _context.FalconTagPolicies.AddAsync(policy, cancellationToken);

    public async Task<IReadOnlyList<HostFalconTag>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.HostFalconTags.ToListAsync(cancellationToken);

    public async Task AddAsync(HostFalconTag row, CancellationToken cancellationToken) =>
        await _context.HostFalconTags.AddAsync(row, cancellationToken);

    public void Remove(HostFalconTag row) => _context.HostFalconTags.Remove(row);
}
