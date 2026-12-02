using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class RestartPolicyRepository : IRestartPolicyRepository
{
    private readonly ApplicationDbContext _context;

    public RestartPolicyRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public Task<RestartPolicySettings?> GetSettingsAsync(CancellationToken cancellationToken) =>
        _context.RestartPolicySettings.FirstOrDefaultAsync(cancellationToken);

    public async Task AddSettingsAsync(RestartPolicySettings settings, CancellationToken cancellationToken) =>
        await _context.RestartPolicySettings.AddAsync(settings, cancellationToken);

    public async Task<IReadOnlyList<RestartDepartmentRule>> GetRulesAsync(CancellationToken cancellationToken) =>
        await _context.RestartDepartmentRules.AsNoTracking().ToListAsync(cancellationToken);

    public async Task ReplaceRulesAsync(IReadOnlyList<RestartDepartmentRule> rules, CancellationToken cancellationToken)
    {
        _context.RestartDepartmentRules.RemoveRange(await _context.RestartDepartmentRules.ToListAsync(cancellationToken));
        await _context.RestartDepartmentRules.AddRangeAsync(rules, cancellationToken);
    }
}
