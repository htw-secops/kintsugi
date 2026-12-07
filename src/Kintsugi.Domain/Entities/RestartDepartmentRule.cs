using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Special treatment by the restart policy for the hosts of one department, as the inventory (Snipe-IT) spells it:
/// developers and IT, say, whose long-running work a surprise restart can undo. See <see cref="RestartTreatment"/>.
/// </summary>
/// <remarks>
/// One rule per department, compared **exactly, ignoring case and surrounding spaces**; a host in no rule, or with no
/// department, gets the standard policy. The rules are replaced as a set by an administrator's save.
/// </remarks>
public class RestartDepartmentRule : BaseEntity
{
    public const int MaxDepartmentLength = 128;
    public const int MinAdvanceNoticeHours = 1;
    public const int MaxAdvanceNoticeHours = 336;
    public const int DefaultAdvanceNoticeHours = 24;

    public string Department { get; private set; } = default!;

    public RestartTreatment Treatment { get; private set; }

    /// <summary>A deadline of their own, in hours, in place of the policy's. Null keeps the policy's.</summary>
    public int? DeadlineHours { get; private set; }

    /// <summary>For <see cref="RestartTreatment.AdvanceNotice"/>: how long before the restart a heads-up is sent that says
    /// exactly when it will be. The reminders name the time from the start regardless.</summary>
    public int AdvanceNoticeHours { get; private set; }

    private RestartDepartmentRule()
    {
    }

    public static RestartDepartmentRule Create(string department, RestartTreatment treatment, int? deadlineHours, int advanceNoticeHours)
    {
        var name = department?.Trim() ?? string.Empty;
        if (name.Length is 0 or > MaxDepartmentLength)
        {
            throw new DomainException($"A department name is between 1 and {MaxDepartmentLength} characters.");
        }

        if (!Enum.IsDefined(treatment))
        {
            throw new DomainException("Unknown restart treatment.");
        }

        if (deadlineHours is < RestartPolicySettings.MinDeadlineHours or > RestartPolicySettings.MaxDeadlineHours)
        {
            throw new DomainException($"A department deadline must be between {RestartPolicySettings.MinDeadlineHours} and {RestartPolicySettings.MaxDeadlineHours} hours.");
        }

        if (advanceNoticeHours is < MinAdvanceNoticeHours or > MaxAdvanceNoticeHours)
        {
            throw new DomainException($"The advance notice must be between {MinAdvanceNoticeHours} and {MaxAdvanceNoticeHours} hours.");
        }

        return new RestartDepartmentRule { Department = name, Treatment = treatment, DeadlineHours = deadlineHours, AdvanceNoticeHours = advanceNoticeHours };
    }
}
