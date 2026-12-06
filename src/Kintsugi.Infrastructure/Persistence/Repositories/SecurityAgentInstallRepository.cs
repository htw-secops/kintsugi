using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class SecurityAgentInstallRepository : ISecurityAgentInstallRepository
{
    private readonly ApplicationDbContext _context;

    public SecurityAgentInstallRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public Task<SecurityAgentInstallPolicy?> GetPolicyAsync(CancellationToken cancellationToken) =>
        _context.SecurityAgentInstallPolicies.FirstOrDefaultAsync(cancellationToken);

    public async Task AddPolicyAsync(SecurityAgentInstallPolicy policy, CancellationToken cancellationToken) =>
        await _context.SecurityAgentInstallPolicies.AddAsync(policy, cancellationToken);

    public Task<SecurityAgentInstallJob?> GetJobAsync(Guid id, CancellationToken cancellationToken) =>
        _context.SecurityAgentInstallJobs.FirstOrDefaultAsync(j => j.Id == id, cancellationToken);

    public async Task<IReadOnlyList<SecurityAgentInstallJob>> GetJobsForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.SecurityAgentInstallJobs.Where(j => j.HostId == hostId).OrderByDescending(j => j.CreatedAtUtc).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SecurityAgentInstallJob>> GetJobsAsync(SecurityInstallStatus status, CancellationToken cancellationToken) =>
        await _context.SecurityAgentInstallJobs.Where(j => j.Status == status).ToListAsync(cancellationToken);

    public Task<int> CountStartedSinceAsync(DateTimeOffset since, CancellationToken cancellationToken) =>
        _context.SecurityAgentInstallJobs.CountAsync(j => j.LastStartedUtc != null && j.LastStartedUtc >= since, cancellationToken);

    public async Task AddJobAsync(SecurityAgentInstallJob job, CancellationToken cancellationToken) =>
        await _context.SecurityAgentInstallJobs.AddAsync(job, cancellationToken);

    public Task<SecurityAgentInstaller?> GetInstallerAsync(Guid id, CancellationToken cancellationToken) =>
        _context.SecurityAgentInstallers.FirstOrDefaultAsync(i => i.Id == id, cancellationToken);

    public Task<SecurityAgentInstaller?> FindInstallerAsync(string provider, string sha256, CancellationToken cancellationToken) =>
        _context.SecurityAgentInstallers.FirstOrDefaultAsync(i => i.Provider == provider && i.Sha256 == sha256.ToLower(), cancellationToken);

    public async Task AddInstallerAsync(SecurityAgentInstaller installer, CancellationToken cancellationToken) =>
        await _context.SecurityAgentInstallers.AddAsync(installer, cancellationToken);

    public async Task<IReadOnlyList<SecurityAgentInstaller>> GetInstallersToCacheAsync(CancellationToken cancellationToken)
    {
        var wanted = _context.SecurityAgentInstallJobs
            .Where(j => j.Status == SecurityInstallStatus.Queued && j.InstallerId != null).Select(j => j.InstallerId!.Value);
        return await _context.SecurityAgentInstallers
            .Where(i => !i.Cached && i.RejectedReason == null && wanted.Contains(i.Id)).ToListAsync(cancellationToken);
    }
}
