using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>Persistence for the AI's cited containment drafts, one row per CVE (<see cref="CveContainmentDraft"/>).</summary>
public interface ICveContainmentDraftRepository
{
    /// <summary>The draft row for this CVE, tracked so a pass can update it; null when none was ever attempted.</summary>
    Task<CveContainmentDraft?> GetAsync(string cveId, CancellationToken cancellationToken);

    /// <summary>Every row, for the pass to decide which CVEs are fresh or backing off.</summary>
    Task<IReadOnlyList<CveContainmentDraft>> GetAllAsync(CancellationToken cancellationToken);

    Task AddAsync(CveContainmentDraft draft, CancellationToken cancellationToken);
}
