using System.Text.Json.Serialization;

namespace Kintsugi.Domain.Enums;

/// <summary>
/// What a Windows agent last said about one printer it was served. Crosses the agent's wire as the member name
/// (<c>printers.rs</c>) and the admin API's the same way, so reordering is safe and renaming is not.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PrinterInstallState
{
    /// <summary>The queue is there with this printer's driver, port and settings: created, adopted from an existing queue
    /// of the same name, brought into line, or already right.</summary>
    Installed,

    /// <summary>The agent tried and the queue is not right. The detail says why.</summary>
    Failed
}
