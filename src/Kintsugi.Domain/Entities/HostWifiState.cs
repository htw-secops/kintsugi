using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// What a device last reported for one Wi-Fi network it was served (<c>POST /api/wifi-results</c>). Accepted only for
/// networks the server would serve that host at the time of the report, so an agent cannot record a network onto itself.
/// Keyed by (host, network), as <see cref="HostPrinterState"/> is by id, and removed with either side.
/// </summary>
public class HostWifiState
{
    public const int MaxDetailLength = 1000;

    public Guid HostId { get; private set; }

    public Guid WifiNetworkId { get; private set; }

    public WifiInstallState State { get; private set; }

    /// <summary>The revision the report was about.</summary>
    public int Revision { get; private set; }

    /// <summary>The agent's words, cut to <see cref="MaxDetailLength"/>. Never holds a passphrase: the agent replaces it.</summary>
    public string? Detail { get; private set; }

    public DateTimeOffset ReportedUtc { get; private set; }

    /// <summary>When a report last said the device was associated with this network. A report that could not tell (null) or
    /// said it was not joined leaves it alone.</summary>
    public DateTimeOffset? LastJoinedUtc { get; private set; }

    /// <summary>The revision that report was about: "joined on this version" compares it with the network's.</summary>
    public int? LastJoinedRevision { get; private set; }

    private HostWifiState()
    {
    }

    public static HostWifiState Record(
        Guid hostId, Guid networkId, WifiInstallState state, int revision, bool? joined, string? detail, DateTimeOffset now)
    {
        var row = new HostWifiState { HostId = hostId, WifiNetworkId = networkId };
        row.Update(state, revision, joined, detail, now);
        return row;
    }

    public void Update(WifiInstallState state, int revision, bool? joined, string? detail, DateTimeOffset now)
    {
        State = state;
        Revision = revision;
        Detail = string.IsNullOrWhiteSpace(detail) ? null : detail.Trim()[..Math.Min(detail.Trim().Length, MaxDetailLength)];
        ReportedUtc = now;
        if (joined == true)
        {
            LastJoinedUtc = now;
            LastJoinedRevision = revision;
        }
    }
}
