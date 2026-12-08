using System.Text.Json.Serialization;

namespace Kintsugi.Domain.Enums;

/// <summary>
/// A printer queue's default for two-sided printing. The member names are Windows' own
/// <c>Set-PrintConfiguration -DuplexingMode</c> values, which the Windows agent passes on unchanged, and they are part of
/// the text a <see cref="Entities.Printer"/>'s signature covers: rename one and every agent refuses that printer.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PrinterDuplex
{
    OneSided,
    TwoSidedLongEdge,
    TwoSidedShortEdge
}
