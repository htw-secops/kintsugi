using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Vulnerabilities.Queries.GetCveRemediation;

/// <summary>
/// What Kintsugi is doing about one CVE and what to do about what it cannot fix: the CVE detail panel's "Fixing it" and
/// "Containing it". Computed on read from the fleet's current state (see <see cref="CveRemediationPlanner"/>), not in the
/// 100-row list query, so it costs nothing until a row is opened. 404 for an unknown CVE, 400 for a malformed id.
/// </summary>
public record GetCveRemediationQuery(string CveId) : IRequest<CveRemediationDto>;

public class GetCveRemediationQueryValidator : AbstractValidator<GetCveRemediationQuery>
{
    public GetCveRemediationQueryValidator() =>
        RuleFor(x => x.CveId).Must(CveId.IsValid).WithMessage("That is not a CVE id.");
}

public class GetCveRemediationQueryHandler : IRequestHandler<GetCveRemediationQuery, CveRemediationDto>
{
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly CveRemediationPlanner _planner;
    private readonly ICveContainmentDraftRepository _drafts;

    public GetCveRemediationQueryHandler(
        IVulnerabilityRepository vulnerabilities, CveRemediationPlanner planner, ICveContainmentDraftRepository drafts)
    {
        _vulnerabilities = vulnerabilities;
        _planner = planner;
        _drafts = drafts;
    }

    public async Task<CveRemediationDto> Handle(GetCveRemediationQuery request, CancellationToken cancellationToken)
    {
        var cveId = request.CveId.Trim().ToUpperInvariant();
        var found = await _vulnerabilities.GetVulnerabilitiesByCveIdAsync([cveId], cancellationToken);
        if (!found.TryGetValue(cveId, out var vulnerability))
        {
            throw new NotFoundException($"No CVE {cveId} is known to this server.");
        }

        var now = DateTimeOffset.UtcNow;
        var plan = (await _planner.PlanAsync([vulnerability], now, cancellationToken)).GetValueOrDefault(cveId) ?? CvePlan.Empty;

        var automatic = vulnerability.KnownExploited
            || (vulnerability.CvssBaseScore is { } score && score >= Commands.PatchKnownExploited.PatchKnownExploitedCommand.CriticalScore);
        // A KEV has one clock per device, so there is no fleet-wide start date.
        var from = automatic && !vulnerability.KnownExploited && vulnerability.PublishedUtc is { } start
            ? start + Commands.PatchKnownExploited.PatchKnownExploitedCommand.ScheduleFirst
            : (DateTimeOffset?)null;

        var needsContainment = plan.NeedsContainment;
        var draft = await _drafts.GetAsync(cveId, cancellationToken);
        var shown = draft is { DraftedUtc: { } drafted }
            ? new ContainmentDraftDto(draft.Steps, draft.Sources, drafted, draft.Model)
            : null;

        return new CveRemediationDto(
            vulnerability.CveId,
            automatic,
            from,
            plan.Subjects,
            plan.Targets.Select(t => t.HostId).Distinct().Count(),
            needsContainment,
            needsContainment ? ContainmentRules.Steps(vulnerability, plan.Subjects) : [],
            vulnerability.NvdReferences.Select(r => new CveReferenceDto(r.Url, r.Tags)).ToList(),
            shown,
            automatic && needsContainment && shown is null,
            UsesDetectionClock: vulnerability.KnownExploited,
            CoverageIncomplete: plan.CoverageIncomplete);
    }
}
