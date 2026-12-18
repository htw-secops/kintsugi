namespace Kintsugi.Domain.Enums;

/// <summary>Where an administrator has taken a remediation task. A task nobody has touched has no row at all.</summary>
public enum RemediationTaskStatus
{
    InProgress,
    Done,
}
