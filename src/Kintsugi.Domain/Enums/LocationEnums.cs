namespace Kintsugi.Domain.Enums;

// The device-location enums (IP-1218). Unlike most enums here these cross the wire as **camelCase strings**, never
// ordinals and never PascalCase, and the agent's request carries them as plain strings so a value a newer agent adds
// cannot fail an older server's whole request (HostLocationWire.Parse maps an unknown word to a safe fallback). The
// spelling is the contract IP-1219's Windows agent writes (clients/windows-agent): satellite, wifi, cellular,
// ipAddress, unknown / timer, wake, networkChange / ok, deviceLocationOff, serviceDisabled, accessDenied, noFix,
// error. Stored by member name; renaming a member is a data migration, adding one is not.

/// <summary>What produced a reading's position.</summary>
public enum LocationSource
{
    Satellite,
    Wifi,
    Cellular,
    IpAddress,
    Unknown,
}

/// <summary>What made the agent take the reading.</summary>
public enum LocationTrigger
{
    Timer,
    Wake,
    NetworkChange,
}

/// <summary>How the agent's last attempt to locate the device went.</summary>
public enum LocationStatus
{
    Ok,
    DeviceLocationOff,
    ServiceDisabled,
    AccessDenied,
    NoFix,
    Error,
}

/// <summary>Reads and writes the location enums as their camelCase wire words.</summary>
public static class HostLocationWire
{
    /// <summary><c>IpAddress</c> becomes <c>ipAddress</c>.</summary>
    public static string ToWire<TEnum>(TEnum value) where TEnum : struct, Enum
    {
        var name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary>The member a wire word names (case-insensitive), or null for a word that is not one.</summary>
    public static TEnum? Parse<TEnum>(string? word) where TEnum : struct, Enum =>
        !string.IsNullOrWhiteSpace(word) && Enum.TryParse<TEnum>(word.Trim(), ignoreCase: true, out var value) && Enum.IsDefined(value)
            ? value
            : null;
}
