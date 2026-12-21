using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Vulnerabilities.Queries.GetCpeMappings;

/// <summary>The mapping queue: everything the fleet has installed, and how far each has got
/// towards being assessable.</summary>
public record GetCpeMappingsQuery : IRequest<IReadOnlyList<CpeMappingDto>>;

public class GetCpeMappingsQueryHandler : IRequestHandler<GetCpeMappingsQuery, IReadOnlyList<CpeMappingDto>>
{
    private readonly IVulnerabilityRepository _repository;

    public GetCpeMappingsQueryHandler(IVulnerabilityRepository repository)
    {
        _repository = repository;
    }

    public async Task<IReadOnlyList<CpeMappingDto>> Handle(GetCpeMappingsQuery request, CancellationToken cancellationToken)
    {
        var mappings = await _repository.GetMappingsAsync(cancellationToken);

        var applicationHostCounts = (await _repository.GetInstalledApplicationSubjectsAsync(cancellationToken))
            .ToDictionary(s => s.Key, s => s.HostCount);

        // Both batched, for the reason GetFindingsAsync is one query rather than N+1: this screen
        // lists every subject the fleet has, so a per-row round trip makes 300 applications 600
        // queries — on the screen an administrator sits on while draining the review backlog.
        var versionsBySubject = await _repository.GetInstalledVersionsBySubjectAsync(cancellationToken);
        var summaries = await _repository.GetAssessmentSummariesAsync(cancellationToken);

        // Operating systems are counted and versioned from the per-host facts rather than from the
        // distinct reported strings, because two hosts reporting the same "Windows 11 Pro 23H2
        // (22631)" can be at different update revisions and are two different questions for NVD.
        var osFacts = await _repository.GetOperatingSystemFactsAsync(cancellationToken);
        var osHostCounts = new Dictionary<string, int>();
        var osVersions = new Dictionary<string, HashSet<string>>();
        var osReasons = new Dictionary<string, string>();

        foreach (var host in osFacts)
        {
            var derived = OperatingSystemSubject.Derive(host.OperatingSystem, host.OperatingSystemId, host.OperatingSystemVersionId);
            if (derived is null)
            {
                continue;
            }

            osHostCounts[derived.SubjectKey] = osHostCounts.GetValueOrDefault(derived.SubjectKey) + 1;

            if (derived.Version is not null)
            {
                if (!osVersions.TryGetValue(derived.SubjectKey, out var versions))
                {
                    versions = new HashSet<string>();
                    osVersions[derived.SubjectKey] = versions;
                }

                versions.Add(derived.Version);
            }
            else if (derived.UnassessableReason is not null)
            {
                // First reason wins. Every host under one subject key that cannot be assessed is
                // unassessable for the same reason, since the reason is a property of what the
                // agent reports rather than of the machine.
                osReasons.TryAdd(derived.SubjectKey, derived.UnassessableReason);
            }
        }

        // CISA's own vendor and product names, for "CISA lists N exploited CVEs for this" — see KevNameMatch.
        var kevNames = await _repository.GetKevProductNamesAsync(cancellationToken);

        var result = new List<CpeMappingDto>(mappings.Count);

        foreach (var mapping in mappings)
        {
            var isOs = mapping.SubjectKind == CpeSubjectKind.OperatingSystem;

            // Computed per read rather than stored — see CpeConfidence for why a second copy of
            // this would only fall out of step with the row it describes.
            var confidence = CpeConfidence.Assess(
                mapping.DisplayName, mapping.Vendor, mapping.Product, mapping.Status, mapping.SuggestionSource);

            var versions = isOs
                ? osVersions.TryGetValue(mapping.SubjectKey, out var found) ? found.OrderBy(v => v).ToList() : new List<string>()
                : versionsBySubject.TryGetValue(mapping.SubjectKey, out var installed) ? installed.ToList() : new List<string>();

            var conflict = CpeComponentIdentity.IsConflict(mapping.SubjectKind, mapping.SubjectKey, mapping.Vendor, mapping.Product);
            var summary = conflict ? null : summaries.GetValueOrDefault(mapping.Id);

            result.Add(new CpeMappingDto(
                mapping.Id,
                mapping.SubjectKind,
                mapping.SubjectKey,
                mapping.DisplayName,
                mapping.Vendor,
                mapping.Product,
                mapping.Status,
                mapping.SuggestionSource,
                mapping.SuggestionNotes,
                mapping.ConfirmedAtUtc,
                isOs ? osHostCounts.GetValueOrDefault(mapping.SubjectKey) : applicationHostCounts.GetValueOrDefault(mapping.SubjectKey),
                versions,
                summary?.MatchCount ?? 0,
                summary?.KnownExploitedCount ?? 0,
                summary?.LastAssessedUtc,
                conflict ? CpeComponentIdentity.ReviewReason : summary?.LastError,
                isOs ? osReasons.GetValueOrDefault(mapping.SubjectKey) : null,
                confidence.Level,
                confidence.Reason,
                conflict ? 0 : KevNameMatch.CountFor(mapping.Vendor, mapping.Product, kevNames)));
        }

        // Suggested first, then a mapping that already puts devices on an exploited CVE (a wrong one shows up as
        // a jump in the KEV backlog, so those are the ones worth a second look), then most widely installed, so
        // the confirmations that buy the most coverage are the ones at the top of the queue.
        return result
            .OrderByDescending(m => m.Status == CpeMappingStatus.Suggested)
            .ThenByDescending(m => m.KnownExploitedCount > 0)
            .ThenByDescending(m => m.HostCount)
            .ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
