namespace Kintsugi.Domain.Entities;

/// <summary>
/// One device as CrowdStrike's own cloud lists it (IP-1320), read hourly by <c>RefreshFalconDevicesCommand</c>. A snapshot:
/// each good pull replaces the whole table, and a bad one leaves it alone. Not a <c>BaseEntity</c>: <see cref="DeviceId"/>
/// (the Falcon AID) is the key. Read by <c>FalconMatch</c>, <c>CrowdStrikeStatus</c> and <c>GetCoverageQuery</c>; see
/// "Coverage: CrowdStrike and Snipe-IT against Kintsugi" in src/CLAUDE.md.
/// </summary>
public class FalconDevice
{
    public const int MaxTextLength = 256;

    public const string ContainmentNormal = "normal";

    public string DeviceId { get; private set; } = default!;
    public string? Hostname { get; private set; }

    /// <summary>Upper-cased and trimmed; null when CrowdStrike has none.</summary>
    public string? Serial { get; private set; }
    public string? Platform { get; private set; }
    public string? ProductType { get; private set; }
    public DateTimeOffset? FirstSeenUtc { get; private set; }
    public DateTimeOffset? LastSeenUtc { get; private set; }

    /// <summary>CrowdStrike's <c>status</c>: <c>normal</c>, <c>containment_pending</c>, <c>contained</c> or
    /// <c>lift_containment_pending</c>.</summary>
    public string Containment { get; private set; } = ContainmentNormal;
    public bool ReducedFunctionality { get; private set; }
    public string? AgentVersion { get; private set; }

    private FalconDevice()
    {
    }

    public static FalconDevice Create(
        string deviceId, string? hostname, string? serial, string? platform, string? productType, DateTimeOffset? firstSeenUtc,
        DateTimeOffset? lastSeenUtc, string? containment, bool reducedFunctionality, string? agentVersion)
    {
        var device = new FalconDevice { DeviceId = Fit(deviceId)! };
        device.Replace(hostname, serial, platform, productType, firstSeenUtc, lastSeenUtc, containment, reducedFunctionality, agentVersion);
        return device;
    }

    public void Replace(
        string? hostname, string? serial, string? platform, string? productType, DateTimeOffset? firstSeenUtc,
        DateTimeOffset? lastSeenUtc, string? containment, bool reducedFunctionality, string? agentVersion)
    {
        Hostname = Fit(hostname);
        Serial = NormalizeSerial(serial);
        Platform = Fit(platform);
        ProductType = Fit(productType);
        FirstSeenUtc = firstSeenUtc;
        LastSeenUtc = lastSeenUtc;
        Containment = Fit(containment)?.ToLowerInvariant() ?? ContainmentNormal;
        ReducedFunctionality = reducedFunctionality;
        AgentVersion = Fit(agentVersion);
    }

    public static string? NormalizeSerial(string? serial) =>
        string.IsNullOrWhiteSpace(serial) ? null : Fit(serial.Trim().ToUpperInvariant());

    private static string? Fit(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length > MaxTextLength ? trimmed[..MaxTextLength] : trimmed;
    }
}
