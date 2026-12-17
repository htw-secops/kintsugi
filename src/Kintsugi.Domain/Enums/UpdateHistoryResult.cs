namespace Kintsugi.Domain.Enums;

/// <summary>
/// How one entry of Windows Update's own history ended, as the Windows agent reads it from the Windows Update Agent API
/// (<c>IUpdateHistoryEntry.ResultCode</c>).
/// </summary>
/// <remarks>
/// Stored by name, so a value can be added but never renamed. The agent sends <c>IN_PROGRESS</c>, <c>SUCCEEDED</c>,
/// <c>SUCCEEDED_WITH_ERRORS</c>, <c>FAILED</c> and <c>ABORTED</c> (see <c>ReportUpdateHistoryCommandValidator.ResultNames</c>).
/// </remarks>
public enum UpdateHistoryResult
{
    InProgress,
    Succeeded,
    SucceededWithErrors,
    Failed,
    Aborted,
}
