using System.Text.Json.Serialization;

namespace Kintsugi.Domain.Enums;

/// <summary>
/// Whether a printer queue holds jobs at the device until the person releases them, and how its driver is told to. Each
/// maker's driver keeps the switch in its own value under the queue's <c>PrinterDriverData</c> key, which is all the Windows
/// agent writes (ported from the NinjaOne printer script). Part of the signed text: renaming a member makes every agent
/// refuse the printers that use it.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PrinterSecurePrint
{
    None,

    /// <summary>Canon's drivers: <c>SecurePrintEnable</c> = 1.</summary>
    Canon,

    /// <summary>Fujifilm's (and Xerox's) drivers: <c>AccountMode</c> = 1.</summary>
    Fujifilm
}
