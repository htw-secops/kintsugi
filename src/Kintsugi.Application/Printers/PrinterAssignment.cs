using System.Net;
using System.Text.Json.Serialization;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Printers;

/// <summary>Why a printer is served to a PC. Crosses the admin API as its name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PrinterMatch
{
    /// <summary>The PC's last reported address is in one of the printer's networks, and its last check-in came from one
    /// of HTW's own internet addresses: it is in that office now.</summary>
    Network,

    /// <summary>The PC is on the printer's list.</summary>
    List,

    /// <summary>The PC has had the printer before and keeps it, as a laptop that visited another office does.</summary>
    Kept
}

public sealed record ServedPrinter(Printer Printer, PrinterMatch Match, int? NetworkPrefix);

/// <summary>
/// Which printers a PC gets, and which becomes its default: the one rule the agent's fetch, the admin screens and the
/// Printer Installer Client gate all read, so they cannot disagree. See "Printers" in <c>src/CLAUDE.md</c>.
/// </summary>
public static class PrinterAssignment
{
    /// <summary>A Windows PC that has not been removed. Windows Server is left out: a print server or a file server
    /// gets no office printers, and nobody prints from one.</summary>
    public static bool IsEligible(Host host) =>
        host.DeletedAtUtc is null
        && PlatformBucket.From(host.OperatingSystem) == PlatformBucket.Windows
        && host.OperatingSystem?.Contains("Server", StringComparison.OrdinalIgnoreCase) != true;

    /// <summary>
    /// The printers <paramref name="host"/> gets, by name: those whose active networks hold its last reported address,
    /// those whose list names it, and those it has had installed before (<see cref="HostPrinterState.EverInstalled"/>).
    /// A printer without a signature is never served: the agent would refuse it anyway.
    /// </summary>
    /// <param name="settings">HTW's own internet addresses. A network match also needs the PC's last check-in to have come
    /// from one of them (<see cref="PrinterSettings.Admits"/>), because a home router hands out the same private ranges an
    /// office does. Null, or no addresses saved, leaves the network match on the subnet alone.</param>
    public static IReadOnlyList<ServedPrinter> ServedTo(
        Host host, IEnumerable<Printer> printers, IEnumerable<HostPrinterState> states, PrinterSettings? settings)
    {
        if (!IsEligible(host))
        {
            return [];
        }

        var inAnOffice = settings?.Admits(host.PublicIpAddress) ?? true;
        var address = inAnOffice && IPAddress.TryParse(host.IpAddress, out var parsed) ? parsed : null;
        var kept = states.Where(s => s.HostId == host.Id && s.EverInstalled).Select(s => s.PrinterId).ToHashSet();
        var served = new List<ServedPrinter>();
        foreach (var printer in printers.Where(p => p.Signature is not null))
        {
            var prefix = address is null ? null : printer.NetworkMatch(address);
            if (prefix is not null)
            {
                served.Add(new ServedPrinter(printer, PrinterMatch.Network, prefix));
            }
            else if (printer.AssignedHostIds.Contains(host.Id))
            {
                served.Add(new ServedPrinter(printer, PrinterMatch.List, null));
            }
            else if (kept.Contains(printer.Id))
            {
                served.Add(new ServedPrinter(printer, PrinterMatch.Kept, null));
            }
        }

        return served.OrderBy(s => s.Printer.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The printer to make the default: the network match with the longest prefix, the name breaking a tie.
    /// None when the PC is in no printer's office, so a PC at home keeps whatever default it has.</summary>
    public static Printer? DefaultOf(IEnumerable<ServedPrinter> served) =>
        served.Where(s => s.Match == PrinterMatch.Network)
            .OrderByDescending(s => s.NetworkPrefix)
            .ThenBy(s => s.Printer.Name, StringComparer.Ordinal)
            .Select(s => s.Printer)
            .FirstOrDefault();
}
