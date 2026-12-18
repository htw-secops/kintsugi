using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// What an administrator did with one remediation task: started it, or marked it done. The tasks themselves are
/// worked out from live data each time (see <c>RemediationTasks</c>), so this row only remembers who did what and
/// when, under the task's stable <see cref="Key"/>.
/// </summary>
/// <remarks>
/// <see cref="Title"/> and <see cref="Kind"/> are kept so a task marked done today still reads properly once the
/// problem has gone and the live data no longer produces it.
/// </remarks>
public class RemediationTaskState : BaseEntity
{
    public const int MaxKeyLength = 160;
    public const int MaxTitleLength = 300;
    public const int MaxKindLength = 16;
    public const int MaxOwnerLength = 200;

    public string Key { get; private set; } = default!;
    public string Title { get; private set; } = default!;
    public string Kind { get; private set; } = default!;
    public RemediationTaskStatus Status { get; private set; }
    public string? Owner { get; private set; }
    public DateTimeOffset? StartedUtc { get; private set; }
    public DateTimeOffset? DoneUtc { get; private set; }

    private RemediationTaskState()
    {
    }

    public static RemediationTaskState Create(string key, string title, string kind) =>
        new() { Key = Cut(key, MaxKeyLength), Title = Cut(title, MaxTitleLength), Kind = Cut(kind, MaxKindLength) };

    public void Start(string? owner, DateTimeOffset now)
    {
        Status = RemediationTaskStatus.InProgress;
        Owner = owner is null ? null : Cut(owner, MaxOwnerLength);
        StartedUtc ??= now;
        DoneUtc = null;
        MarkUpdated();
    }

    public void MarkDone(string? owner, DateTimeOffset now)
    {
        Status = RemediationTaskStatus.Done;
        Owner = owner is null ? Owner : Cut(owner, MaxOwnerLength);
        StartedUtc ??= now;
        DoneUtc = now;
        MarkUpdated();
    }

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];
}
