using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface ICveTreatmentRepository
{
    /// <summary>Every treatment, untracked, for the exposure report.</summary>
    Task<IReadOnlyList<CveTreatment>> GetAllReadOnlyAsync(CancellationToken cancellationToken);

    /// <summary>The treatment for a CVE (upper case), tracked so it can be changed or removed; null when there is none.</summary>
    Task<CveTreatment?> GetAsync(string cveId, CancellationToken cancellationToken);

    Task AddAsync(CveTreatment treatment, CancellationToken cancellationToken);
    void Remove(CveTreatment treatment);
}
