using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.RestartPolicy;

/// <summary>
/// The restart policy for one host: the fleet's, unless the host's department has a rule. Pure, so the rule is in one
/// place and tested without a database.
/// </summary>
public static class RestartPolicyResolver
{
    public const string Standard = "standard";
    public const string AdvanceNotice = "advance-notice";
    public const string Exempt = "exempt";

    public const string RolloutOff = "off";
    public const string RolloutPrompts = "prompts";
    public const string RolloutEnforce = "enforce";

    public static HostRestartPolicyDto For(string? department, RestartPolicySettings settings, IReadOnlyList<RestartDepartmentRule> rules, bool urgent = false)
    {
        var name = department?.Trim();
        var rule = string.IsNullOrEmpty(name) ? null : rules.FirstOrDefault(r => string.Equals(r.Department, name, StringComparison.OrdinalIgnoreCase));
        var deadlineHours = rule?.DeadlineHours ?? settings.DeadlineHours;

        return new HostRestartPolicyDto(
            RestartPolicySettings.DeadlineDaysForOlderAgents(deadlineHours),
            settings.QuietHours,
            settings.SnoozeOptionList,
            settings.BusyExtensionHours,
            settings.FinalWarningMinutes,
            settings.CountdownMinutes,
            // Always on: a row saved before the hold became fixed may still say false, and the agent must never hear it.
            true,
            rule?.Treatment switch
            {
                RestartTreatment.AdvanceNotice => AdvanceNotice,
                RestartTreatment.Exempt => Exempt,
                _ => Standard,
            },
            rule?.Treatment == RestartTreatment.AdvanceNotice ? rule.AdvanceNoticeHours : 0,
            settings.Rollout switch
            {
                RestartRollout.Prompts => RolloutPrompts,
                RestartRollout.Enforce => RolloutEnforce,
                _ => RolloutOff,
            },
            deadlineHours,
            settings.MaxUptimeDays,
            // Only the standard treatment: an exempt or advance-notice department keeps its rule. Every other field stays the regular
            // value, so an agent that predates this reads the regular schedule and ignores the flag.
            urgent && rule?.Treatment is not (RestartTreatment.AdvanceNotice or RestartTreatment.Exempt));
    }
}
