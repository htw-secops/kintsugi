using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Wifi;

// The admin UI's shapes, mirrored by hand in web/lib/data/models/ (see .claude/rules/hand-mirrored-dtos.md).
// NOTHING in this section has a passphrase property: it is write-only on the admin API, and a test serialises each one.

public sealed record WifiPilotHostDto(Guid Id, string Name);

/// <param name="Served">Devices the network is served to now. The counts below are over those devices.</param>
/// <param name="Current">Installed at the current revision.</param>
/// <param name="Older">Installed, but at an older revision.</param>
/// <param name="Waiting">Served, with nothing reported yet.</param>
/// <param name="JoinedCurrent">Last joined at the current revision.</param>
/// <param name="InstalledAnyRevision">Installed at any revision: what the delete confirmation counts.</param>
public sealed record WifiNetworkDto(
    Guid Id,
    string Ssid,
    WifiSecurity Security,
    bool Hidden,
    bool Windows,
    bool MacOs,
    bool Linux,
    bool Everyone,
    IReadOnlyList<WifiPilotHostDto> PilotHosts,
    IReadOnlyList<string> Replaces,
    int Revision,
    DateTimeOffset UpdatedUtc,
    string? UpdatedBy,
    int Served,
    int Current,
    int Older,
    int Failed,
    int NotApplicable,
    int Waiting,
    int JoinedCurrent,
    int InstalledAnyRevision);

/// <summary>One device a network is served to. <paramref name="State"/> is an install state's name, or "Waiting".</summary>
public sealed record WifiNetworkHostDto(
    Guid HostId,
    string Hostname,
    string Platform,
    string State,
    int? Revision,
    string? Detail,
    DateTimeOffset? ReportedUtc,
    DateTimeOffset? LastJoinedUtc,
    int? LastJoinedRevision);

/// <summary>One network on the host page's Wi-Fi panel.</summary>
public sealed record HostWifiDto(
    Guid NetworkId,
    string Ssid,
    int NetworkRevision,
    string State,
    int? Revision,
    string? Detail,
    DateTimeOffset? ReportedUtc,
    DateTimeOffset? LastJoinedUtc,
    int? LastJoinedRevision);

// The agents' shapes, mirrored by hand in each agent's wifi module (clients/*/src).

/// <summary>An unknown device gets an empty list.</summary>
public sealed record AgentWifiNetworksDto(IReadOnlyList<AgentWifiNetworkDto> Networks);

/// <summary>The only DTO that carries the passphrase. It reaches an agent's own fetch over mutual TLS and nothing else.</summary>
/// <param name="Signature">Over <c>WifiNetwork.CanonicalTextFor</c> of the fields beside it, checked by the agent before it acts.</param>
public sealed record AgentWifiNetworkDto(
    Guid Id,
    int Revision,
    string Ssid,
    WifiSecurity Security,
    string Passphrase,
    bool Hidden,
    IReadOnlyList<string> Replaces,
    string Signature)
{
    /// <summary>A record's own ToString prints every property, and this one holds the passphrase.</summary>
    public override string ToString() => $"AgentWifiNetworkDto {{ Id = {Id}, Revision = {Revision} }}";
}
