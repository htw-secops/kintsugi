using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class CveTreatmentRepository : ICveTreatmentRepository
{
    private readonly ApplicationDbContext _context;

    public CveTreatmentRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<CveTreatment>> GetAllReadOnlyAsync(CancellationToken cancellationToken) =>
        await _context.CveTreatments.AsNoTracking().ToListAsync(cancellationToken);

    public Task<CveTreatment?> GetAsync(string cveId, CancellationToken cancellationToken) =>
        _context.CveTreatments.FirstOrDefaultAsync(t => t.CveId == cveId, cancellationToken);

    public async Task AddAsync(CveTreatment treatment, CancellationToken cancellationToken) =>
        await _context.CveTreatments.AddAsync(treatment, cancellationToken);

    public void Remove(CveTreatment treatment) => _context.CveTreatments.Remove(treatment);
}
