using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.LogCollections;

/// <summary>What the page shows of one collection. <c>Status</c> is the effective one: "Requested", "Collecting",
/// "Completed" or "Failed" (a request nobody picked up in 24 hours is Failed, with the reason).</summary>
public record LogCollectionDto(
    Guid Id,
    string Status,
    DateTimeOffset RequestedUtc,
    string RequestedBy,
    int PeriodDays,
    string Detail,
    DateTimeOffset ExpiresUtc,
    DateTimeOffset? ClaimedUtc,
    DateTimeOffset? CompletedUtc,
    string? FailureReason,
    int EntryCount,
    long SizeBytes,
    DateTimeOffset? TruncatedBeforeUtc,
    DateTimeOffset KeepUntilUtc);

/// <summary>A collection without its content, as the repository reads it for the page.</summary>
public record LogCollectionSummary(
    Guid Id,
    Guid HostId,
    LogCollectionStatus Status,
    DateTimeOffset RequestedUtc,
    string RequestedBy,
    int PeriodDays,
    LogCollectionDetail Detail,
    DateTimeOffset ExpiresUtc,
    DateTimeOffset? ClaimedUtc,
    DateTimeOffset? CompletedUtc,
    string? FailureReason,
    int EntryCount,
    long SizeBytes,
    DateTimeOffset? TruncatedBeforeUtc,
    string Actions = "")
{
    public LogCollectionDto ToDto(DateTimeOffset now)
    {
        var withFixes = Actions.Length > 0;
        var status = LogCollection.EffectiveStatus(Status, ExpiresUtc, ClaimedUtc, now, withFixes);
        return new LogCollectionDto(
            Id, status.ToString(), RequestedUtc, RequestedBy, PeriodDays, Detail.ToString(), ExpiresUtc, ClaimedUtc, CompletedUtc,
            LogCollection.EffectiveFailureReason(Status, FailureReason, ExpiresUtc, ClaimedUtc, now, withFixes),
            EntryCount, SizeBytes, TruncatedBeforeUtc, (CompletedUtc ?? RequestedUtc) + LogCollection.Retention);
    }

    public static LogCollectionSummary From(LogCollection c) => new(
        c.Id, c.HostId, c.Status, c.RequestedUtc, c.RequestedBy, c.PeriodDays, c.Detail, c.ExpiresUtc, c.ClaimedUtc, c.CompletedUtc,
        c.FailureReason, c.EntryCount, c.SizeBytes, c.TruncatedBeforeUtc, c.Actions);
}

/// <summary>A collection's hardware facts, as <c>HardwareFacts</c> JSON, and the fixes that collection asked for.</summary>
public record LogCollectionHardware(string HardwareJson, DateTimeOffset CompletedUtc, string Actions);

/// <summary>What an agent is handed when it asks: the id to answer with, and what to read.</summary>
/// <param name="HardwareCheck">Read the machine's hardware facts too (Windows agent 0.41.0 and later; others ignore it).</param>
/// <param name="Actions">Fixes to carry out: "memory-test", "device-updates". Strings, so an agent skips one it does not know
/// rather than failing to read the request.</param>
public record LogCollectionRequestDto(Guid Id, int PeriodDays, string Detail, bool HardwareCheck = false, IReadOnlyList<string>? Actions = null);

/// <summary>One line of a collected log. <c>Sev</c> is "Critical", "Error", "Warning" or "Info".</summary>
public record LogEntryDto(DateTimeOffset T, string Sev, string Src, string Msg);

public record LogEntriesPageDto(int Total, IReadOnlyList<LogEntryDto> Items);

public record LogDownloadDto(string FileName, byte[] Zip);
