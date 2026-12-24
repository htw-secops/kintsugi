using Kintsugi.Domain.Common;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// What the last remediation check saw: when it ran and which tasks were open then. One row, replaced by every check.
/// The next check compares against it, so a task that was open and has gone is closed as "the problem is gone" rather
/// than vanishing from the list with nothing to show for it.
/// </summary>
public class RemediationCheck : BaseEntity
{
    public DateTimeOffset CheckedUtc { get; private set; }

    /// <summary>The open tasks as JSON: key, title and kind, so a task that has since gone still reads properly when it is closed.</summary>
    public string OpenTasksJson { get; private set; } = "[]";

    private RemediationCheck()
    {
    }

    public static RemediationCheck Create(DateTimeOffset now, string openTasksJson)
    {
        var check = new RemediationCheck();
        check.Record(now, openTasksJson);
        return check;
    }

    public void Record(DateTimeOffset now, string openTasksJson)
    {
        CheckedUtc = now;
        OpenTasksJson = openTasksJson;
        MarkUpdated();
    }
}
