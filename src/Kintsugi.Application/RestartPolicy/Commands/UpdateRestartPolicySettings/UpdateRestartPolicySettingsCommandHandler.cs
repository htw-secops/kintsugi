using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.RestartPolicy.Queries.GetRestartPolicySettings;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.RestartPolicy.Commands.UpdateRestartPolicySettings;

public class UpdateRestartPolicySettingsCommandHandler : IRequestHandler<UpdateRestartPolicySettingsCommand, RestartPolicySettingsDto>
{
    private readonly IRestartPolicyRepository _repository;
    private readonly IHostRepository _hosts;
    private readonly IUnitOfWork _unitOfWork;

    public UpdateRestartPolicySettingsCommandHandler(IRestartPolicyRepository repository, IHostRepository hosts, IUnitOfWork unitOfWork)
    {
        _repository = repository;
        _hosts = hosts;
        _unitOfWork = unitOfWork;
    }

    public async Task<RestartPolicySettingsDto> Handle(UpdateRestartPolicySettingsCommand request, CancellationToken cancellationToken)
    {
        var settings = await _repository.GetSettingsAsync(cancellationToken);
        if (settings is null)
        {
            settings = RestartPolicySettings.Create(
                request.DeadlineHours, request.QuietHours, request.SnoozeOptions, request.BusyExtensionHours, request.FinalWarningMinutes, request.CountdownMinutes, request.DeferDuringCalls);
            await _repository.AddSettingsAsync(settings, cancellationToken);
        }
        else
        {
            settings.Update(
                request.DeadlineHours, request.QuietHours, request.SnoozeOptions, request.BusyExtensionHours, request.FinalWarningMinutes, request.CountdownMinutes, request.DeferDuringCalls);
        }

        settings.SetRollout(request.Rollout);
        settings.SetMaxUptimeDays(request.MaxUptimeDays);

        var rules = request.DepartmentRules
            .Select(r => RestartDepartmentRule.Create(r.Department, r.Treatment, r.DeadlineHours, r.AdvanceNoticeHours))
            .ToList();
        await _repository.ReplaceRulesAsync(rules, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return await RestartPolicySettingsReader.ReadAsync(_repository, _hosts, cancellationToken);
    }
}
