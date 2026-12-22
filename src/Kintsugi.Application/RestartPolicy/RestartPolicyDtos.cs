using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.RestartPolicy;

public record RestartDepartmentRuleDto(string Department, RestartTreatment Treatment, int? DeadlineHours, int AdvanceNoticeHours)
{
    public static RestartDepartmentRuleDto FromEntity(RestartDepartmentRule rule) =>
        new(rule.Department, rule.Treatment, rule.DeadlineHours, rule.AdvanceNoticeHours);
}

/// <summary>What an administrator sees and edits: the policy, the department rules, and the departments in use so a rule can
/// be chosen rather than typed.</summary>
public record RestartPolicySettingsDto(
    int DeadlineHours,
    string QuietHours,
    IReadOnlyList<string> SnoozeOptions,
    int BusyExtensionHours,
    int FinalWarningMinutes,
    int CountdownMinutes,
    bool DeferDuringCalls,
    IReadOnlyList<RestartDepartmentRuleDto> DepartmentRules,
    IReadOnlyList<string> KnownDepartments,
    RestartRollout Rollout = RestartRollout.Off,
    int MaxUptimeDays = 0)
{
    public static RestartPolicySettingsDto From(
        RestartPolicySettings settings, IEnumerable<RestartDepartmentRule> rules, IEnumerable<string> knownDepartments) =>
        new(
            settings.DeadlineHours,
            settings.QuietHours,
            settings.SnoozeOptionList,
            settings.BusyExtensionHours,
            settings.FinalWarningMinutes,
            settings.CountdownMinutes,
            settings.DeferDuringCalls,
            rules.OrderBy(r => r.Department, StringComparer.OrdinalIgnoreCase).Select(RestartDepartmentRuleDto.FromEntity).ToList(),
            knownDepartments.ToList(),
            settings.Rollout,
            settings.MaxUptimeDays);
}

/// <summary>
/// The restart policy for one host, sent to its agent in the check-in response (<c>CreateHostResult.RestartPolicy</c>). The
/// department is applied on the server and never leaves it: the agent is told what to do, not where the host is filed.
/// </summary>
/// <param name="Treatment"><c>standard</c>, <c>advance-notice</c> or <c>exempt</c>.</param>
/// <param name="AdvanceNoticeHours">For <c>advance-notice</c>, how long before the restart the heads-up goes out; otherwise 0.</param>
/// <param name="DeadlineDays">The deadline in whole days, rounded up, for a Windows agent older than 0.78.0, which reads
/// nothing else and must still parse the answer (<see cref="RestartPolicySettings.DeadlineDaysForOlderAgents"/>).</param>
/// <param name="DeadlineHours">The deadline itself, which 0.78.0 and later read in place of the days.</param>
/// <param name="Rollout"><c>off</c>, <c>prompts</c> or <c>enforce</c>: the fleet's <see cref="RestartPolicySettings.Rollout"/>, which
/// the agent adds to its own switch files. An agent that predates it ignores it and keeps using the files alone.</param>
/// <param name="MaxUptimeDays"><see cref="RestartPolicySettings.MaxUptimeDays"/>: up this many days counts as a restart needed,
/// 0 for off. The Windows agent reads it from 0.84.0; an older one ignores it.</param>
/// <param name="Urgent">The PC is a week or more out of date (<see cref="RestartUrgency"/>) and its treatment is standard: the agent
/// restarts it one hour after its updates finish, with a 30-minute warning and a 5-minute countdown and no snooze or extension
/// (its own fixed numbers, not settings). Every other field here stays the regular value, so an agent that predates this ignores it
/// and keeps the regular schedule.</param>
public record HostRestartPolicyDto(
    int DeadlineDays,
    string QuietHours,
    IReadOnlyList<string> SnoozeOptions,
    int BusyExtensionHours,
    int FinalWarningMinutes,
    int CountdownMinutes,
    bool DeferDuringCalls,
    string Treatment,
    int AdvanceNoticeHours,
    string Rollout = RestartPolicyResolver.RolloutOff,
    int DeadlineHours = 0,
    int MaxUptimeDays = 0,
    bool Urgent = false);
