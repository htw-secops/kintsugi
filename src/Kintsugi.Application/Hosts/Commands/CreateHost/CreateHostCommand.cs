using System.Text.Json;
using System.Text.Json.Serialization;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Hosts.Commands.CreateHost;

// CheckInMinute: the minute-of-hour (0-59) this host currently checks in on — see
// clients/macos-agent/src/checkin_schedule.rs. Fed to ICheckInLoadBalancer so the response can
// tell the host to move to a different minute if this one is overloaded.
//
// AgentVersion: the reporting agent's own build version (CARGO_PKG_VERSION, sent by every
// agent's RegisterHostRequest). Optional only so that agents predating the field still check in;
// current builds always send it.
//
// RestartRequired / RestartBecause: whether the host needs a restart for updates it has already
// installed, and what for. Only the Linux agent sends them today; null from anything else means
// "not reported", which leaves what the server has — see Host.RecordRestartState.
//
// OperatingSystemId / OperatingSystemVersionId: the machine-readable operating system facts the
// vulnerability assessment needs, which OperatingSystem itself does not carry — os-release's ID
// and VERSION_ID on Linux, and the build with its update revision on Windows. macOS sends
// neither: sw_vers already puts the exact version into OperatingSystem. Both are null from an
// agent predating them, which OperatingSystemSubject reports as an unassessable host rather than
// guessing at — see Host.OperatingSystemVersionId for why guessing the Windows revision would be
// actively misleading.
//
// LoggedInUser: who is logged on right now, as the agent names them (the console owner on macOS,
// every interactive session's account on Windows, every loginctl user on Linux, comma-separated).
// Null when nobody is, or from an agent predating the field; either way Host.RecordLoggedInUser
// keeps the last name it heard, which is what makes a host findable by its owner on the Hosts
// screen. No length rule, for RestartBecause's reason: the entity cuts it to the column instead.
//
// WindowsUpdateState: what the Windows agent can see about servicing beyond the build and revision
// above — whether a restart is pending, the last Windows Update scan and its result, and the Windows
// Update policy (WSUS, deferral, pause). It is a JSON object kept as the agent sent it, because this
// step only stores it so it can be seen arriving; nothing judges it yet. Null means "not reported"
// and keeps what the server has. See clients/windows-agent/src/update_state.rs.
//
// TrayRunning: whether the person signed in at the console has a tray app running (IP-994). Only the
// Windows agent sends it (clients/windows-agent/src/presence.rs, console_tray_running), and only when it
// can tell; null from it, from the macOS and Linux agents and from an older Windows agent leaves the last
// answer in place — see Host.RecordTrayRunning. False makes the host Pending (HostStanding).
//
// DiskEncryption: the system volume's encryption, "on", "off", "suspended" or "unknown" (IP-1011). All three agents
// send it (BitLocker, FileVault, LUKS — each agent's disk_encryption.rs); null from an older agent keeps the last
// answer, an unknown within 7 days of a definite answer keeps it, and any other word is ignored — see
// Host.RecordDiskEncryption. A string, not an enum, so a word a newer
// agent adds cannot fail an older server's check-in.
//
// HardwareInventory: what a Windows PC is made of (machine, cellular, external monitors), from the Windows agent only
// (clients/windows-agent/src/hardware_inventory.rs, IP-1135), for the Snipe-IT sync and the host page. Typed, and read
// through HardwareInventoryJsonConverter, which drops a malformed value inside it rather than failing the check-in. Sent
// only when it changed or once a day, so null is the common case and keeps what the server holds.
//
// WindowsUpdate: why a Windows host is or is not getting updates (the Windows Update policy and the last update
// scan), read-only, from the Windows agent only (clients/windows-agent/src/update_diagnostics.rs). Null from every
// other agent and from an older Windows one changes nothing - see Host.RecordWindowsUpdate.
//
// IsServer: whether the agent detected that it runs on a server (IP-1128) — ProductType on Windows
// (system_info::is_server), on Linux `graphical.target` as the default target and display-manager.service loaded (both is
// an end-user device, anything else a server). Neither agent patches a server by itself, so this is the
// server's record of a decision the agent has already made, kept as Host.Role. The macOS agent never sends it (a Mac is
// never a server), and neither does an agent built before it; null keeps the stored role — see Host.RecordRole.
//
// ServerRunFinishedUtc: when this server's agent last finished a server patch run (IP-1130 stores it; the agents send it from
// IP-1131). It rides on the next check-in rather than a route of its own, so nginx's agent regex needs no change. Null keeps
// what is stored. A finish after the pending Do now clears it — see Host.RecordServerRunFinished.
//
// LastBootUtc: when the host last booted (IP-1131), sent by the Windows and Linux agents (GetTickCount64, /proc/stat's
// btime) and shown by the Servers view as uptime. Null (macOS, an older agent, a failed read) keeps what is stored — see
// Host.RecordLastBoot.
//
// RunningKernel: the kernel a Linux host is running, `uname -r` (IP-1340), so a kernel package of another ABI is "installed, not
// running" and not counted as an open KEV. Null keeps what is stored — see Host.RecordRunningKernel.
public record CreateHostCommand(
    string Hostname,
    string SerialNumber,
    int CheckInMinute = 0,
    string? OperatingSystem = null,
    string? IpAddress = null,
    bool? OperatingSystemUpdateAvailable = null,
    string? OperatingSystemLatestVersion = null,
    string? AgentVersion = null,
    string? OperatingSystemId = null,
    string? OperatingSystemVersionId = null,
    bool? RestartRequired = null,
    string? RestartBecause = null,
    string? LoggedInUser = null,
    JsonElement? WindowsUpdateState = null,
    bool? TrayRunning = null,
    string? DiskEncryption = null,
    WindowsUpdateReport? WindowsUpdate = null,
    [property: JsonConverter(typeof(HardwareInventoryJsonConverter))] HardwareInventory? HardwareInventory = null,
    bool? IsServer = null,
    DateTimeOffset? ServerRunFinishedUtc = null,
    DateTimeOffset? LastBootUtc = null,
    string? RunningKernel = null) : IRequest<CreateHostResult>, IAgentScopedRequest
{
    /// <summary>The address the check-in reached the server from, set by HostsController from the connection and never
    /// read from the body: an agent cannot vouch for where it is, which is the point of PrinterSettings.Admits.</summary>
    [JsonIgnore]
    public string? PublicIpAddress { get; init; }
}

/// <summary>
/// <paramref name="SuggestedCheckInMinute"/> is only ever non-null when
/// <see cref="ICheckInLoadBalancer"/> decides this host's current check-in minute is carrying more
/// load than others — the agent persists it and reschedules itself accordingly (see
/// checkin_schedule::apply). Deliberately not folded into <see cref="HostDto"/>: that's a durable
/// resource shape reused by the hosts listing/detail endpoints, where a per-check-in suggestion
/// wouldn't mean anything.
///
/// <see cref="RemovalRequested"/> repeats <c>Host.RemovalRequested</c> at the top level because that is where every
/// agent reads it (RegisterHostResponse in clients/*-agent, <c>#[serde(default)]</c>, so a missing field is false and
/// the agent carries on). Until 2026-12 it was only inside <c>host</c>, so no agent ever uninstalled itself: see the
/// ClearUndeliveredRemovalRequests migration, which cleared the requests that piled up meanwhile.
/// CheckInAnswerShapeTests pins where it lands.
/// </summary>
public record CreateHostResult(HostDto Host, bool WasCreated, int? SuggestedCheckInMinute, Kintsugi.Application.RestartPolicy.HostRestartPolicyDto? RestartPolicy = null)
{
    public bool RemovalRequested => Host.RemovalRequested;

    /// <summary>
    /// The address this server wants its agents to call (<see cref="Common.Interfaces.IAgentApiOptions"/>, from
    /// <c>AGENT_API_BASE_URL</c>), or null when that is unset. Set by <c>HostsController.Create</c>, never derived from
    /// the request. Each agent's <c>api_address::follow</c> tries a check-in there and moves only if it answers, keeping
    /// the address it came from as a fallback; it ignores a different host or a non-https address, so this can move the
    /// fleet between the server's own ports (8443 to 443, IP-1110) and nowhere else.
    /// </summary>
    public string? AgentApiBaseUrl { get; init; }

    /// <summary>
    /// For a server only (IP-1130): its patch mode and whether it may patch now, decided here at each check-in by
    /// <see cref="ServerPatchDecision"/> so the window, its time zone and Do now are judged in one place. Null for an
    /// end-user device, whose agent runs the end-user cycle and never reads it. Read at the top level, beside
    /// <see cref="RestartPolicy"/>, by the agents' server patch run (IP-1131). CheckInAnswerShapeTests pins where it lands.
    /// </summary>
    public ServerPatchingDto? ServerPatching { get; init; }

    /// <summary>
    /// This host's effective device-location setting (IP-1218): its own override, else the fleet's, resolved by
    /// <see cref="Kintsugi.Application.Location.LocationPolicyResolver"/>. It rides on the check-in so a host that is not
    /// collecting learns it has been switched on at its next check-in; it is not in <c>patching-policy</c>, which is
    /// fleet-wide and carries no host identity. Sent to every host; only an agent that collects location reads it.
    /// </summary>
    public Kintsugi.Application.Location.HostLocationPolicyDto? Location { get; init; }

    /// <summary>
    /// For a Linux host (IP-1341): the source packages with a known-exploited or critical finding on it, at most
    /// <see cref="MaxExplainedPackages"/>, worst first. The Linux agent answers each with what installed packages depend
    /// on it, in <c>RegisterApplicationsCommand.PackageDependants</c>, so a finding can say "Needed by: gnome-shell, gjs".
    /// Read at the top level, beside <see cref="ServerPatching"/>, by <c>RegisterHostResponse.explain_packages</c>; an agent
    /// that predates it ignores the field, and an empty list asks for nothing. Package names only.
    /// </summary>
    public IReadOnlyList<string> ExplainPackages { get; init; } = [];

    public const int MaxExplainedPackages = 10;
}
