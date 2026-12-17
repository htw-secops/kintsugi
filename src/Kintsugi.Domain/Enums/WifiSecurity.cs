using System.Text.Json.Serialization;

namespace Kintsugi.Domain.Enums;

/// <summary>
/// The security a managed Wi-Fi network uses. The PSK family only: there is deliberately no open member (a managed laptop
/// that auto-joins an open SSID can be lured onto a lookalike) and no enterprise one (nothing to test it against, and a Mac
/// takes 802.1X only from a configuration profile). Crosses the agents' wire and the admin API as the member name, so an
/// agent that does not know a word fails only that network and Enterprise can be added later; reordering is safe and
/// renaming is not. See "Wi-Fi networks" in <c>src/CLAUDE.md</c>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WifiSecurity
{
    Wpa2Personal,
    Wpa3Personal,
    Wpa2Wpa3Personal
}
