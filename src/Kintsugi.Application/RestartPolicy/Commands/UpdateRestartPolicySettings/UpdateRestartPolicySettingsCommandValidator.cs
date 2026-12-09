using FluentValidation;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.RestartPolicy.Commands.UpdateRestartPolicySettings;

public class UpdateRestartPolicySettingsCommandValidator : AbstractValidator<UpdateRestartPolicySettingsCommand>
{
    public const int MaxRules = 100;

    public UpdateRestartPolicySettingsCommandValidator()
    {
        RuleFor(x => x.DeadlineHours).InclusiveBetween(RestartPolicySettings.MinDeadlineHours, RestartPolicySettings.MaxDeadlineHours);
        RuleFor(x => x.QuietHours).Must(RestartPolicySettings.IsValidQuietHours).WithMessage(RestartPolicySettings.QuietHoursMessage);
        // Stop at the null: Must would otherwise throw on it and answer 500 where this should be a 400.
        RuleFor(x => x.SnoozeOptions).Cascade(CascadeMode.Stop).NotNull()
            .Must(options => options.Count > 0 && options.All(RestartPolicySettings.AllowedSnoozeOptions.Contains) && options.Distinct().Count() == options.Count)
            .WithMessage(RestartPolicySettings.SnoozeOptionsMessage);
        RuleFor(x => x.DeferDuringCalls).Equal(true).WithMessage(RestartPolicySettings.DeferDuringCallsMessage);
        RuleFor(x => x.BusyExtensionHours).InclusiveBetween(0, RestartPolicySettings.MaxBusyExtensionHours);
        RuleFor(x => x.FinalWarningMinutes).InclusiveBetween(RestartPolicySettings.MinFinalWarningMinutes, RestartPolicySettings.MaxFinalWarningMinutes);
        RuleFor(x => x.Rollout).IsInEnum();
        RuleFor(x => x.MaxUptimeDays).InclusiveBetween(0, RestartPolicySettings.MaxMaxUptimeDays).WithMessage(RestartPolicySettings.MaxUptimeDaysMessage);
        RuleFor(x => x.CountdownMinutes).InclusiveBetween(RestartPolicySettings.MinCountdownMinutes, RestartPolicySettings.MaxCountdownMinutes);

        RuleFor(x => x.DepartmentRules).Cascade(CascadeMode.Stop).NotNull().Must(r => r.Count <= MaxRules).WithMessage($"At most {MaxRules} department rules.");
        RuleForEach(x => x.DepartmentRules).ChildRules(rule =>
        {
            rule.RuleFor(r => r.Department).NotEmpty().MaximumLength(RestartDepartmentRule.MaxDepartmentLength);
            rule.RuleFor(r => r.Treatment).IsInEnum();
            rule.RuleFor(r => r.DeadlineHours).InclusiveBetween(RestartPolicySettings.MinDeadlineHours, RestartPolicySettings.MaxDeadlineHours).When(r => r.DeadlineHours is not null);
            rule.RuleFor(r => r.AdvanceNoticeHours).InclusiveBetween(RestartDepartmentRule.MinAdvanceNoticeHours, RestartDepartmentRule.MaxAdvanceNoticeHours);
        });
        // One rule per department, compared as hosts are: ignoring case and surrounding spaces.
        RuleFor(x => x.DepartmentRules)
            .Must(rules => rules.Select(r => r.Department?.Trim().ToLowerInvariant()).Distinct().Count() == rules.Count)
            .When(x => x.DepartmentRules is not null)
            .WithMessage("A department can have only one rule.");
    }
}
