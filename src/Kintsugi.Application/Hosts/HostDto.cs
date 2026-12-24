using System.Text.Json;
using System.Text.Json.Serialization;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Application.UpgradePaths;

namespace Kintsugi.Application.Hosts;

/// <summary>What the device's agent last found for one security tool. Vendor-neutral: <c>Provider</c> is a plain id such as
/// <c>crowdstrike_falcon</c>, so a new brand is a new value. <c>CheckedAtUtc</c> is when the agent ran the check (up to an hour
/// old); it is not the vendor's own "last seen". <c>InstallEnabled</c> is whether the device has its per-device install switch
/// (the <c>security-agent-install-enabled</c> file): true allowed, false not allowed, null an older agent that did not say.</summary>
public record SecurityToolDto(
    string Provider, string Status, string? StatusReason, string? Version, DateTimeOffset CheckedAtUtc, DateTimeOffset LastReportedUtc,
    bool? InstallEnabled = null);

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
    SnipeIt.SnipeItOfficePlacement? Office = null,
    HostRole Role = HostRole.EndUserDevice,
    string? CrowdStrike = null,
    string? CrowdStrikeReason = null,
    HostSnipeDto? Snipe = null,
    string? Membership = null)
{
    // Membership (IP-1343): inUse, stockReady, stockRetiring or unknown (FleetMembershipRules.Word); null before the first Snipe-IT sync, read as in use.
    // The Hosts tiles and Patch Health leave stockRetiring out of their figures (web/lib/presentation/patch_health/patch_health_model.dart).

    // IP-1130. The five patching fields below are nullable and left out of the JSON when null, so the check-in answer can
    // drop them (CreateHostCommandHandler.ForAgent sets all five to null): an agent reads its word on patching from the
    // top-level serverPatching, never from here, and an end-user device's answer stays as it was before IP-1130.
    // HostDto.FromEntity always sets PatchMode and PatchRunPending, so the admin UI still gets both on every host.
    // CheckInAnswerShapeTests pins both halves.

    /// <summary>When this server may patch itself (IP-1130), by name. Manual on every end-user device, where it means
    /// nothing. Read by <c>host_mapper.dart</c>, which reads a name it does not know, or none, as Manual.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ServerPatchMode? PatchMode { get; init; }

    /// <summary>The saved weekly window, or null when none has been saved. Kept when the mode is not Window.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ServerPatchWindowDto? PatchWindow { get; init; }

    /// <summary>When Do now was last pressed, and whether it is still waiting for a run to finish after it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? PatchRunRequestedUtc { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PatchRunPending { get; init; }

    /// <summary>When the server's agent last reported a server patch run finished: "Last patched".</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastServerRunFinishedUtc { get; init; }

    /// <summary>When the host last booted (IP-1131), which the Servers view shows as uptime. Null (never reported) leaves
    /// it out of the JSON, and the check-in answer always drops it (ForAgent), so an agent's answer is unchanged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastBootUtc { get; init; }

    /// <summary>The kernel a Linux host is running (IP-1340), `uname -r`. Null leaves it out of the JSON, and the check-in answer
    /// always drops it (ForAgent). Not shown by the admin UI yet.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RunningKernel { get; init; }

    /// <summary>
    /// Whether Kintsugi holds a current BitLocker recovery key for this host (IP-1158): <c>escrowed</c> or <c>missing</c>,
    /// and null (left out) where the question does not arise, a host that is not Windows or whose BitLocker is not on or
    /// suspended. <c>missing</c> is the "Key not escrowed" signal, the number to watch while escrow moves off NinjaOne. Set
    /// by the Hosts list and the single-host read through <see cref="WithRecoveryKey"/>; read by <c>host_mapper.dart</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecoveryKeyEscrow { get; init; }

    public const string RecoveryKeyEscrowed = "escrowed";
    public const string RecoveryKeyMissing = "missing";

    /// <summary>This DTO with <see cref="RecoveryKeyEscrow"/> worked out from whether the host holds a current key. Only a
    /// Windows host with BitLocker on or suspended is asked: FileVault and LUKS are reported, never escrowed (IP-1157).</summary>
    public HostDto WithRecoveryKey(bool hasCurrentKey) => this with
    {
        RecoveryKeyEscrow = RecoveryKeyEscrowOf(OperatingSystem, DiskEncryption, hasCurrentKey),
    };

    /// <summary>The one rule behind <see cref="RecoveryKeyEscrow"/>, shared with the host page's <c>HostActivityDto</c>.</summary>
    public static string? RecoveryKeyEscrowOf(string? operatingSystem, string? diskEncryption, bool hasCurrentKey) =>
        diskEncryption is "on" or "suspended" && PlatformBucket.From(operatingSystem) == PlatformBucket.Windows
            ? (hasCurrentKey ? RecoveryKeyEscrowed : RecoveryKeyMissing)
            : null;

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
            HardwareInventoryReportedUtc: includeHardware ? host.HardwareInventoryReportedUtc : null)
        {
            // Last in the record and set by name, so the positional list above needs no placeholder for the
            // fields between them. On the wire by name (HostRole's converter), read by host_mapper.dart.
            Role = host.Role,
            PatchMode = host.PatchMode,
            PatchWindow = ServerPatchWindowDto.From(host.PatchWindow),
            PatchRunRequestedUtc = host.PatchRunRequestedUtc,
            PatchRunPending = host.PatchRunPending,
            LastServerRunFinishedUtc = host.LastServerRunFinishedUtc,
            LastBootUtc = host.LastBootUtc,
            RunningKernel = host.RunningKernel,
        };
    }
}

/// <summary>
/// A server's weekly window on the wire (IP-1130): <c>day</c> by name (<c>Sunday</c>), <c>start</c> as <c>HH:mm</c> wall-clock
/// time in <c>timeZone</c>, an IANA name. The same shape is read back by <c>SetServerPatchModeCommand</c> and written and
/// read by the admin UI's <c>host_mapper.dart</c> and <c>HostRepositoryImpl.setPatchMode</c>.
/// </summary>
public record ServerPatchWindowDto(string Day, string Start, int Hours, string TimeZone)
{
    public static ServerPatchWindowDto? From(ServerPatchWindow? window) => window is null
        ? null
        : new(window.Day.ToString(), window.Start.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), window.Hours, window.TimeZone);
}

/// <summary>
/// The check-in answer's word to a server (IP-1130), at the top level of <c>CreateHostResult</c> as <c>serverPatching</c>:
/// its mode by name, and whether it may patch now (<see cref="ServerPatchDecision"/>). Sent only to a server; null for an
/// end-user device. The agents act on <c>patchNow</c> in IP-1131 and never decide it themselves.
/// </summary>
public record ServerPatchingDto(ServerPatchMode Mode, bool PatchNow)
{
    public static ServerPatchingDto? For(Host host, DateTimeOffset now) => host.Role == HostRole.Server
        ? new(host.PatchMode, ServerPatchDecision.PatchNow(host, now))
        : null;
}
