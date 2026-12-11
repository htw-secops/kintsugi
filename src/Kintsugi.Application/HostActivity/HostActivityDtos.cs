using Kintsugi.Application.PatchFailures;

namespace Kintsugi.Application.HostActivity;

public record HostEventDto(
    Guid Id,
    DateTimeOffset OccurredUtc,
    string Kind,
    string Subject,
    string? FromVersion,
    string? ToVersion,
    string? Actor,
    string? Detail,
    int Count);

/// <param name="Kind">"Application", "OperatingSystem", or "FeatureUpgrade": a Windows release the agent is moving the
/// host to, which Patch now does not install.</param>
/// <param name="AvailableVersion">Known for the operating system and a feature upgrade only: an application's own
/// update check says one is available, not which version.</param>
/// <param name="Failed">An open failure exists for it.</param>
/// <param name="Note">Where a feature upgrade stands, in the agent's words: why it waits, or that it is installing.</param>
/// <param name="Installing">A feature upgrade the agent is installing now.</param>
public record PendingUpdateDto(
    string Name, string Kind, string? CurrentVersion, string? AvailableVersion, bool Failed, string? Note = null, bool Installing = false);

public record HostActivityDto(
    Guid HostId,
    string Hostname,
    string? OperatingSystem,
    string? AgentVersion,
    string Status,
    DateTimeOffset? LastSeenUtc,
    int RetentionMonths,
    IReadOnlyList<HostEventDto> Events,
    IReadOnlyList<PendingUpdateDto> PendingUpdates,
    IReadOnlyList<PatchFailureDto> OpenFailures,
    DateTimeOffset? LastPatchedUtc,
    int PatchedLast30Days,
    DateTimeOffset? RestartRequiredSinceUtc = null,
    string? RestartRequiredBecause = null,
    string? LastLoggedInUser = null,
    string? RecoveryKeyEscrow = null);

public record HostActivitySettingsDto(int RetentionMonths);
