using MediatR;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.RestartPolicy.Commands.UpdateRestartPolicySettings;

public record RestartDepartmentRuleInput(string Department, RestartTreatment Treatment, int? DeadlineDays, int AdvanceNoticeHours = 24);

/// <summary>Saves the fleet restart policy and replaces its department rules, in one request.</summary>
public record UpdateRestartPolicySettingsCommand(
    int DeadlineDays,
    string QuietHours,
    IReadOnlyList<string> SnoozeOptions,
    int BusyExtensionHours,
    int FinalWarningMinutes,
    int CountdownMinutes,
    bool DeferDuringCalls,
    IReadOnlyList<RestartDepartmentRuleInput> DepartmentRules) : IRequest<RestartPolicySettingsDto>;
