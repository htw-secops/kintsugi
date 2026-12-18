using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Vulnerabilities.Commands.RequestCvePatchNow;

/// <summary>
/// Patch now for every host that has a signed update waiting for an application or operating system a CVE affects
/// (the CVE row's button). It is the same urgency override the hourly pass raises for known-exploited and Critical
/// CVEs (<c>PatchKnownExploitedCommand</c>), for any other CVE an administrator decides cannot wait. Returns how many
/// runs it raised.
/// </summary>
/// <remarks>
/// Only what <see cref="CveRemediationPlanner"/> puts in <c>PatchingOnSchedule</c>: a host with an unexpired run is
/// already <c>PatchNowRaised</c> and is skipped, so a second press does nothing. The run carries no script, as ever
/// (see "Forcing a patch run out of cycle" in src/CLAUDE.md): the agent runs only a script a person signed.
/// <paramref name="RequestedBy"/> is the signed-in administrator, set by the controller and never read from the body.
/// </remarks>
public record RequestCvePatchNowCommand(string CveId, string RequestedBy) : IRequest<CvePatchNowResultDto>;

public class RequestCvePatchNowCommandValidator : AbstractValidator<RequestCvePatchNowCommand>
{
    public RequestCvePatchNowCommandValidator() =>
        RuleFor(x => x.CveId).Must(CveId.IsValid).WithMessage("That is not a CVE id.");
}

public class RequestCvePatchNowCommandHandler : IRequestHandler<RequestCvePatchNowCommand, CvePatchNowResultDto>
{
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly CveRemediationPlanner _planner;
    private readonly IForcedPatchRunRepository _forcedRuns;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;

    public RequestCvePatchNowCommandHandler(
        IVulnerabilityRepository vulnerabilities, CveRemediationPlanner planner, IForcedPatchRunRepository forcedRuns,
        IHostEventRecorder events, IUnitOfWork unitOfWork)
    {
        _vulnerabilities = vulnerabilities;
        _planner = planner;
        _forcedRuns = forcedRuns;
        _events = events;
        _unitOfWork = unitOfWork;
    }

    public async Task<CvePatchNowResultDto> Handle(RequestCvePatchNowCommand request, CancellationToken cancellationToken)
    {
        var cveId = request.CveId.Trim().ToUpperInvariant();
        if (!(await _vulnerabilities.GetVulnerabilitiesByCveIdAsync([cveId], cancellationToken)).TryGetValue(cveId, out var vulnerability))
        {
            throw new NotFoundException($"No CVE {cveId} is known to this server.");
        }

        var now = DateTimeOffset.UtcNow;
        var plan = (await _planner.PlanAsync([vulnerability], now, cancellationToken)).GetValueOrDefault(cveId) ?? CvePlan.Empty;

        foreach (var target in plan.Targets)
        {
            var run = ForcedPatchRun.Request(target.HostId, target.Name, target.Platform, now, ForcedPatchRun.DefaultLifetime);
            if (vulnerability.KnownExploited)
                run.RequireVerification(cveId, IAutomaticPatchGuard.ManualKevRequester);
            await _forcedRuns.AddAsync(run, cancellationToken);
            await _events.PatchNowRequestedAsync(target.HostId, target.Name, request.RequestedBy, now, cancellationToken);
        }

        if (plan.Targets.Count > 0)
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return new CvePatchNowResultDto(plan.Targets.Count);
    }
}
