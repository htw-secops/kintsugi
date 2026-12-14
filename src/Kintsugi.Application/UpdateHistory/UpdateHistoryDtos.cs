namespace Kintsugi.Application.UpdateHistory;

/// <param name="Operation">"Install" or "Uninstall".</param>
/// <param name="Result">"InProgress", "Succeeded", "SucceededWithErrors", "Failed" or "Aborted".</param>
/// <param name="CauseTitle">For a failed install (including one that finished with errors): why, in plain words, from the
/// same list a failed Patch now uses. Null for every other row.</param>
public record UpdateHistoryEntryDto(
    DateTimeOffset OccurredUtc,
    string Title,
    string Operation,
    string Result,
    string? ErrorCode,
    string? CauseTitle = null,
    string? Explanation = null,
    string? SuggestedFix = null);

/// <param name="LastReportedUtc">When the agent last sent its list; null when this host never has (an empty list
/// cannot be told from "never sent").</param>
/// <param name="Retrying">Kintsugi has an open Windows update failure for this host and is retrying it until it installs
/// (it is also in Autonomy and on the Activity tab).</param>
public record UpdateHistoryDto(
    Guid HostId, string Hostname, IReadOnlyList<UpdateHistoryEntryDto> Entries, DateTimeOffset? LastReportedUtc, bool Retrying = false);
