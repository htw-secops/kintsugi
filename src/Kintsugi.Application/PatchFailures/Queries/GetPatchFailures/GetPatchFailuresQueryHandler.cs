using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.PatchFailures.Queries.GetPatchFailures;

public class GetPatchFailuresQueryHandler : IRequestHandler<GetPatchFailuresQuery, IReadOnlyList<PatchFailureDto>>
{
    private readonly IPatchFailureRepository _repository;
    private readonly IVulnerabilityRepository _vulnerabilities;

    public GetPatchFailuresQueryHandler(IPatchFailureRepository repository, IVulnerabilityRepository vulnerabilities)
    {
        _repository = repository;
        _vulnerabilities = vulnerabilities;
    }

    public async Task<IReadOnlyList<PatchFailureDto>> Handle(GetPatchFailuresQuery request, CancellationToken cancellationToken)
    {
        var failures = await _repository.GetAllAsync(cancellationToken);
        if (!failures.Any(f => f.RepairDraftedUtc is not null))
        {
            return failures;
        }

        // The same CVEs the "waiting for a signature" Slack notice names (DraftPatchFailureRepairsCommandHandler), so the
        // person signing sees what the signature fixes. Matched on the lower-cased application name, as that command does.
        var cvesByApplication = (await _vulnerabilities.GetKnownExploitedApplicationCveMatchesAsync(cancellationToken))
            .Concat(await _vulnerabilities.GetVulnCheckListedApplicationCveMatchesAsync(cancellationToken))
            .GroupBy(m => m.SubjectKey.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(m => m.CveId).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList());

        return failures
            .Select(f => f.RepairDraftedUtc is not null && cvesByApplication.TryGetValue(f.ApplicationName.ToLowerInvariant(), out var cves)
                ? f with { ExploitedCves = cves }
                : f)
            .ToList();
    }
}
