using System.Text.Json.Serialization;

namespace Kintsugi.Domain.Enums;

/// <summary>
/// When a server may patch itself (IP-1130), set per server by an administrator in the Hosts page's Servers view. The
/// Kintsugi server, not the agent, decides at each check-in whether the server may patch now
/// (<see cref="Entities.ServerPatchDecision"/>), and says so in the check-in answer's <c>serverPatching</c>.
/// <see cref="Entities.Host.IsInMaintenance"/> still holds everything, whatever the mode.
/// </summary>
/// <remarks>
/// Stored and sent by <b>name</b>, so a mode can be added but never renamed. The admin UI's mapper reads a name it does
/// not know as <see cref="Manual"/>, the mode that does nothing by itself. <see cref="Manual"/> is first so that the
/// enum's default is the safe one too.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ServerPatchMode
{
    /// <summary>Nothing happens until an administrator presses Do now. Every server starts here.</summary>
    Manual,

    /// <summary>Patch, and restart if the operating system says it needs one, at any check-in with something pending.</summary>
    Anytime,

    /// <summary>Only inside a weekly window (<see cref="Entities.ServerPatchWindow"/>), or when Do now is pending.</summary>
    Window,
}
