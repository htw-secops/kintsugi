using MediatR;
using Kintsugi.Application.Autonomy.Queries.GetAutonomy;
using Kintsugi.Application.Autonomy.Queries.GetMostExposedDevices;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.ScriptApproval.Queries.GetApprovedScripts;
using Kintsugi.Application.Vulnerabilities.Queries.GetCpeMappings;
using Kintsugi.Application.Vulnerabilities.Queries.GetExposedApplications;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Remediation.Queries;

/// <summary>The remediation tasks, worked out now from what the other screens know, with what administrators did to them.</summary>
public record GetRemediationQuery : IRequest<RemediationDto>;

public class GetRemediationQueryHandler : IRequestHandler<GetRemediationQuery, RemediationDto>
{
    private readonly ISender _sender;
    private readonly IRemediationRepository _states;

    public GetRemediationQueryHandler(ISender sender, IRemediationRepository states)
    {
        _sender = sender;
        _states = states;
    }

    public async Task<RemediationDto> Handle(GetRemediationQuery request, CancellationToken cancellationToken)
    {
        var apps = await _sender.Send(new GetExposedApplicationsQuery(), cancellationToken);
        var mappings = await _sender.Send(new GetCpeMappingsQuery(), cancellationToken);
        var scripts = await _sender.Send(new GetUpgradeScriptsOverviewQuery(), cancellationToken);
        var autonomy = await _sender.Send(new GetAutonomyQuery("30d"), cancellationToken);
        var states = await _states.GetAllAsync(cancellationToken);
        var devices = await _sender.Send(new GetMostExposedDevicesQuery(1), cancellationToken);

        var input = new RemediationInputs(
            apps.Applications,
            devices?.TotalDevices,
            mappings.Count(m => m.Status == CpeMappingStatus.Suggested),
            scripts.AwaitingReview,
            autonomy.Causes);

        var check = await _states.GetCheckAsync(cancellationToken);
        var tasks = RemediationTasks.Build(input, states, DateTimeOffset.UtcNow);
        return new RemediationDto(tasks
            .OrderBy(t => Array.IndexOf(new[] { "now", "next", "later", "blocked", "done" }, t.Group))
            .ThenBy(t => t.Kind == "kev" ? 0 : 1)
            .ToList(), devices?.ValidUntilUtc, check?.CheckedUtc, check?.CheckedUtc + Commands.RemediationCheckSchedule.Interval);
    }
}
