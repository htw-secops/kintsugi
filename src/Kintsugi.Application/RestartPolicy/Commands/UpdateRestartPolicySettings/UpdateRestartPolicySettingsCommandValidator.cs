using FluentValidation;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.RestartPolicy.Commands.UpdateRestartPolicySettings;

public class UpdateRestartPolicySettingsCommandValidator : AbstractValidator<UpdateRestartPolicySettingsCommand>
{
    public const int MaxRules = 100;

    public UpdateRestartPolicySettingsCommandValidator()
    {
        RuleFor(x => x.DeadlineDays).InclusiveBetween(RestartPolicySettings.MinDeadlineDays, RestartPolicySettings.MaxDeadlineDays);
        RuleFor(x => x.QuietHours).Must(RestartPolicySettings.IsValidQuietHours).WithMessage("Quiet hours must look like 22:00-05:00, and start and end at different times.");
        RuleFor(x => x.SnoozeOptions).NotNull()
            .Must(options => options.All(RestartPolicySettings.AllowedSnoozeOptions.Contains) && options.Distinct().Count() == options.Count)
            .WithMessage($"Snooze options can only be {string.Join(", ", RestartPolicySettings.AllowedSnoozeOptions)}, each at most once.");
        RuleFor(x => x.BusyExtensionHours).InclusiveBetween(1, RestartPolicySettings.MaxBusyExtensionHours);
        RuleFor(x => x.FinalWarningMinutes).InclusiveBetween(RestartPolicySettings.MinFinalWarningMinutes, RestartPolicySettings.MaxFinalWarningMinutes);
        RuleFor(x => x.CountdownMinutes).InclusiveBetween(RestartPolicySettings.MinCountdownMinutes, RestartPolicySettings.MaxCountdownMinutes);

        RuleFor(x => x.DepartmentRules).Cascade(CascadeMode.Stop).NotNull().Must(r => r.Count <= MaxRules).WithMessage($"At most {MaxRules} department rules.");
        RuleForEach(x => x.DepartmentRules).ChildRules(rule =>
        {
            rule.RuleFor(r => r.Department).NotEmpty().MaximumLength(RestartDepartmentRule.MaxDepartmentLength);
            rule.RuleFor(r => r.Treatment).IsInEnum();
            rule.RuleFor(r => r.DeadlineDays).InclusiveBetween(RestartPolicySettings.MinDeadlineDays, RestartPolicySettings.MaxDeadlineDays).When(r => r.DeadlineDays is not null);
            rule.RuleFor(r => r.AdvanceNoticeHours).InclusiveBetween(RestartDepartmentRule.MinAdvanceNoticeHours, RestartDepartmentRule.MaxAdvanceNoticeHours);
        });
        // One rule per department, compared as hosts are: ignoring case and surrounding spaces.
        RuleFor(x => x.DepartmentRules)
            .Must(rules => rules.Select(r => r.Department?.Trim().ToLowerInvariant()).Distinct().Count() == rules.Count)
            .When(x => x.DepartmentRules is not null)
            .WithMessage("A department can have only one rule.");
    }
}
