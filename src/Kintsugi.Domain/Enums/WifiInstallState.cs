using System.Text.Json.Serialization;

namespace Kintsugi.Domain.Enums;

/// <summary>What an agent last said about one Wi-Fi network it was served. Crosses the wire as the member name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WifiInstallState
{
    /// <summary>The profile is there with this network's settings: written, adopted, or already right.</summary>
    Installed,

    /// <summary>The agent tried and the profile is not right. The detail says why.</summary>
    Failed,

    /// <summary>The device has no Wi-Fi hardware (on Linux, no NetworkManager). A quiet state, not a failure.</summary>
    NotApplicable
}
