using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// What a Windows agent last reported for one printer it was served (<c>POST /api/printer-results</c>). Accepted only for
/// printers the server would serve that host at the time of the report, so an agent cannot record a printer onto itself.
/// </summary>
/// <remarks>
/// <see cref="EverInstalled"/> is what makes a network-assigned printer stay on a laptop that leaves the office: a
/// printer this host has had is still served to it (<c>PrinterAssignment.ServedTo</c>), as the NinjaOne script, which
/// never removed one, left it. Taking the host off a printer's list, or deleting the printer, deletes this row, which is
/// what ends that.
/// </remarks>
public class HostPrinterState : BaseEntity
{
    public const int MaxDetailLength = 1000;

    public Guid HostId { get; private set; }

    public Guid PrinterId { get; private set; }

    public PrinterInstallState State { get; private set; }

    /// <summary>The agent's words: what it did ("adopted the existing queue", "set duplex") or why it failed.</summary>
    public string? Detail { get; private set; }

    public DateTimeOffset ReportedUtc { get; private set; }

    /// <summary>Whether any report from this host has said Installed. A later failure does not clear it.</summary>
    public bool EverInstalled { get; private set; }

    private HostPrinterState()
    {
    }

    public static HostPrinterState Record(Guid hostId, Guid printerId, PrinterInstallState state, string? detail, DateTimeOffset reportedUtc)
    {
        var row = new HostPrinterState { HostId = hostId, PrinterId = printerId };
        row.Update(state, detail, reportedUtc);
        return row;
    }

    public void Update(PrinterInstallState state, string? detail, DateTimeOffset reportedUtc)
    {
        State = state;
        Detail = string.IsNullOrWhiteSpace(detail) ? null : detail.Trim()[..Math.Min(detail.Trim().Length, MaxDetailLength)];
        ReportedUtc = reportedUtc;
        EverInstalled |= state == PrinterInstallState.Installed;
        MarkUpdated();
    }
}
