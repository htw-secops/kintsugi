namespace Kintsugi.Application.UpdateHistory;

/// <param name="Operation">"Install" or "Uninstall".</param>
/// <param name="Result">"InProgress", "Succeeded", "SucceededWithErrors", "Failed" or "Aborted".</param>
public record UpdateHistoryEntryDto(DateTimeOffset OccurredUtc, string Title, string Operation, string Result, string? ErrorCode);

/// <param name="LastReportedUtc">When the agent last sent its list; null when this host never has (an empty list
/// cannot be told from "never sent").</param>
public record UpdateHistoryDto(Guid HostId, string Hostname, IReadOnlyList<UpdateHistoryEntryDto> Entries, DateTimeOffset? LastReportedUtc);
