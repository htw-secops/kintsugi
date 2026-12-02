using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class RestartReportRepository : IRestartReportRepository
{
    private readonly ApplicationDbContext _context;

    public RestartReportRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public Task<bool> ExistsAsync(Guid hostId, DateTimeOffset requiredAtUtc, CancellationToken cancellationToken) =>
        _context.RestartReports.AnyAsync(r => r.HostId == hostId && r.RequiredAtUtc == requiredAtUtc, cancellationToken);

    public async Task AddAsync(RestartReport report, CancellationToken cancellationToken) =>
        await _context.RestartReports.AddAsync(report, cancellationToken);
}
