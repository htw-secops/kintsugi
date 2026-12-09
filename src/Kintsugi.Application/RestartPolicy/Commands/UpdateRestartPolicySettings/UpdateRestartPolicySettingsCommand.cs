using MediatR;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.RestartPolicy.Commands.UpdateRestartPolicySettings;

public record RestartDepartmentRuleInput(string Department, RestartTreatment Treatment, int? DeadlineHours, int AdvanceNoticeHours = 24);

/// <summary>Saves the fleet restart policy and replaces its department rules, in one request. A request without
/// <paramref name="Rollout"/> switches the policy off, and one without <paramref name="MaxUptimeDays"/> the uptime restart: the
/// safe reading of a client that does not know about them.</summary>
public record UpdateRestartPolicySettingsCommand(
    int DeadlineHours,
    string QuietHours,
    IReadOnlyList<string> SnoozeOptions,
    int BusyExtensionHours,
    int FinalWarningMinutes,
    int CountdownMinutes,
    bool DeferDuringCalls,
    IReadOnlyList<RestartDepartmentRuleInput> DepartmentRules,
    RestartRollout Rollout = RestartRollout.Off,
    int MaxUptimeDays = 0) : IRequest<RestartPolicySettingsDto>;
