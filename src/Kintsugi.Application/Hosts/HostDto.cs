using System.Text.Json;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Hosts;

/// <summary>What the device's agent last found for one security tool. Vendor-neutral: <c>Provider</c> is a plain id such as
/// <c>crowdstrike_falcon</c>, so a new brand is a new value. <c>CheckedAtUtc</c> is when the agent ran the check (up to an hour
/// old); it is not the vendor's own "last seen".</summary>
public record SecurityToolDto(
    string Provider, string Status, string? StatusReason, string? Version, DateTimeOffset CheckedAtUtc, DateTimeOffset LastReportedUtc);

public record HostDto(
    Guid Id,
    string Hostname,
    string SerialNumber,
    string? OperatingSystem,
    string? IpAddress,
    HostStatus Status,
    DateTimeOffset? LastSeenUtc,
    string? AgentVersion,
    bool? OperatingSystemUpdateAvailable,
    string? OperatingSystemLatestVersion,
    int AppUpdatesAvailableCount,
    int UnpatchedCveCount,
    int PatchedCveCount,
    bool RemovalRequested,
    DateTimeOffset? RestartRequiredSinceUtc = null,
    string? RestartRequiredBecause = null,
    string? LatestAgentVersion = null,
    AgentUpdateState AgentUpdateState = AgentUpdateState.Unknown,
    string? Organization = null,
    string? Department = null,
    string? Location = null,
    string? Model = null,
    string? AssignedShortName = null,
    bool HasAssignedPerson = false,
    string Health = HostStanding.Healthy,
    string? HealthReason = null,
    int FailedPatchCount = 0,
    bool Unstable = false,
    string? LastLoggedInUser = null,
    bool InMaintenance = false,
    DateTimeOffset? MaintenanceUntilUtc = null,
    string? MaintenanceReason = null,
    string? PatchCompliance = null,
    string? PatchComplianceReason = null,
    JsonElement? WindowsUpdateState = null,
    bool? TrayRunning = null,
    string? DiskEncryption = null,
    HostAssetDto? Asset = null,
    DateTimeOffset? WarrantyEndsUtc = null,
    string? WarrantySource = null,
    DateTimeOffset? WarrantyCheckedUtc = null,
    string? SecurityAgents = null,
    string? SecurityAgentsReason = null,
    bool SecurityAgentDeviceIdChanged = false,
    IReadOnlyList<SecurityToolDto>? SecurityTools = null,
    string? WindowsUpgrade = null,
    bool WindowsNoLongerServiced = false,
    HardwareInventory? HardwareInventory = null,
    DateTimeOffset? HardwareInventoryReportedUtc = null,
    SnipeIt.SnipeItOfficePlacement? Office = null)
{
    /// <summary>
    /// <c>Status</c> is <see cref="Host.StatusAt"/> as of now, not the stored column: the column
    /// only ever records that the host was online at its last check-in, and the Hosts screen
    /// needs to know whether it still is.
    /// </summary>
    /// <remarks>
    /// <c>Health</c>, <c>FailedPatchCount</c> and <c>Unstable</c> are only complete when the caller passes the open
    /// patch failures and the device-health verdict, as the Hosts list does. <c>Asset</c> is filled only when the caller
    /// passes the host's asset register record, as both the list and the single-host read do. A caller that cannot (a single host by
    /// id) gets the part that comes from the host itself: its agent and when it was last seen. <c>HardwareInventory</c> is
    /// filled only with <paramref name="includeHardware"/>, which the single-host read passes and the list does not: up to
    /// sixteen monitors and a cellular block per PC is the host page's detail, not something every poll of the Hosts list
    /// should carry for the whole fleet. <c>Office</c> (where the server placed the PC for its monitors' Snipe-IT location,
    /// IP-1137) is set by the single-host read only, with <c>with</c>, for the same reason.
    /// </remarks>
    public static HostDto FromEntity(
        Host host,
        int appUpdatesAvailableCount = 0,
        int unpatchedCveCount = 0,
        int patchedCveCount = 0,
        string? latestAgentVersion = null,
        AgentUpdateState agentUpdateState = AgentUpdateState.Unknown,
        int failedPatchCount = 0,
        bool unstable = false,
        IReadOnlyList<WindowsPatchBaseline>? windowsBaselines = null,
        AssetRecord? asset = null,
        bool includeHardware = false)
    {
        var now = DateTimeOffset.UtcNow;
        // Null baselines means the caller did not load them (a single host by id): no verdict, not "compliant".
        var compliance = windowsBaselines is null
            ? null
            : WindowsPatchCompliance.Of(host.OperatingSystem, host.OperatingSystemVersionId, host.LastSeenUtc, windowsBaselines, now, host.RestartRequiredSinceUtc is not null, host.WuScanUpdatesFound, host.WuScanAtUtc);
        // Why a PC is stuck below the target release, and what the agent is doing about it (IP-1125). For a build that is no
        // longer serviced it is the next thing an administrator asks, so it rides on that reason too.
        var upgrade = FeatureUpgradeStatus.Describe(host.WindowsUpdateStateJson, host.OperatingSystem);
        if (upgrade is not null && compliance is { State: WindowsPatchCompliance.UnsupportedOs } unsupported)
        {
            compliance = unsupported with { Reason = $"{unsupported.Reason}. {upgrade}" };
        }
        var standing = HostStanding.Of(failedPatchCount, agentUpdateState, host.LastSeenUtc, now, compliance, host.TrayRunning);

        return new(
            host.Id,
            host.Hostname,
            host.SerialNumber,
            host.OperatingSystem,
            host.IpAddress,
            host.StatusAt(DateTimeOffset.UtcNow),
            host.LastSeenUtc,
            host.AgentVersion,
            host.OperatingSystemUpdateAvailable,
            host.OperatingSystemLatestVersion,
            appUpdatesAvailableCount,
            unpatchedCveCount,
            patchedCveCount,
            host.RemovalRequested,
            host.RestartRequiredSinceUtc,
            host.RestartRequiredBecause,
            latestAgentVersion,
            agentUpdateState,
            host.Organization,
            host.Department,
            host.Location,
            host.Model,
            // Only the short form leaves the server here. The full name and the email are read through a Reveal.
            AssignedPerson.ShortName(host.AssignedName),
            host.AssignedName is not null || host.AssignedEmail is not null,
            standing.State,
            standing.Reason,
            failedPatchCount,
            unstable,
            host.LastLoggedInUser,
            host.IsInMaintenance(DateTimeOffset.UtcNow),
            host.MaintenanceUntilUtc,
            host.MaintenanceReason,
            compliance?.State,
            compliance?.Reason,
            host.WindowsUpdateStateJson is { } json ? JsonSerializer.Deserialize<JsonElement>(json) : null,
            host.TrayRunning,
            host.DiskEncryption,
            HostAssetDto.From(asset),
            host.WarrantyEndsUtc,
            host.WarrantySource,
            host.WarrantyCheckedUtc,
            WindowsUpgrade: upgrade,
            HardwareInventory: includeHardware ? HardwareInventory.FromStored(host.HardwareInventoryJson) : null,
            HardwareInventoryReportedUtc: includeHardware ? host.HardwareInventoryReportedUtc : null);
    }
}
