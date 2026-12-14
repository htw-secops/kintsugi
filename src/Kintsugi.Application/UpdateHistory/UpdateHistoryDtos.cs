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
/// <param name="Retrying">Kintsugi has an open Windows update failure for this host (it is also in Autonomy and on the Activity tab).</param>
/// <param name="AutoRetry">False when a retry could not help (a full disk, or a cause the agent repairs): nothing is retried by
/// Kintsugi for it.</param>
/// <param name="RetriesUsed">Automatic Patch nows already made for this failure, out of <paramref name="MaxRetries"/>.</param>
/// <param name="NextRetryUtc">Earliest the next try can happen (it is sent with the PC's next report); null once stopped.</param>
/// <param name="RetryStopped">The tries are used up: the failure stays open for a person.</param>
public record UpdateHistoryDto(
    Guid HostId,
    string Hostname,
    IReadOnlyList<UpdateHistoryEntryDto> Entries,
    DateTimeOffset? LastReportedUtc,
    bool Retrying = false,
    bool AutoRetry = true,
    int RetriesUsed = 0,
    int MaxRetries = 0,
    DateTimeOffset? NextRetryUtc = null,
    bool RetryStopped = false);
