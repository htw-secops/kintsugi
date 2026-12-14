using System.Net;
using System.Text.Json.Serialization;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.SnipeIt;

/// <summary>Whether the server placed a PC in an office, and if not, why. Crosses the admin API as its name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SnipeItOfficeStatus
{
    /// <summary>On an office internet address, and its LAN address is in one of the office networks.</summary>
    InOffice,

    /// <summary>The Printers page lists no office internet addresses, so no PC is in an office (fail closed).</summary>
    NoOfficeAddresses,

    /// <summary>Its last check-in did not come from one of the office internet addresses, or came from none known.</summary>
    NotOnOfficeAddress,

    /// <summary>On an office internet address, but its LAN address is in none of Settings > Snipe-IT's office networks.</summary>
    NoMatchingNetwork,
}

/// <summary>Where the server placed a PC. <see cref="LocationId"/> and <see cref="Network"/> are set only for
/// <see cref="SnipeItOfficeStatus.InOffice"/>.</summary>
public sealed record SnipeItOfficePlacement(SnipeItOfficeStatus Status, int? LocationId, string? Network, string? LocationName, string Reason)
{
    public bool InOffice => Status == SnipeItOfficeStatus.InOffice;
}

/// <summary>
/// Which office a PC is in, for its monitors (IP-1137). Decided here on the server, from what the server saw, and never
/// from anything the agent says about itself.
/// </summary>
/// <remarks>
/// <para><b>In an office</b>: <see cref="Host.PublicIpAddress"/>, which <c>HostsController.Create</c> takes from the
/// connection (nginx's X-Forwarded-For) and overwrites whatever the body carried, is admitted by the Printers page's
/// office internet addresses (<see cref="PrinterSettings.Admits"/>, the one list; no second one here). <b>An empty list
/// means no PC is in an office</b>, the opposite of printers, where empty means no check: a monitor checked out to the
/// wrong office is wrong data in the asset register, so this fails closed and the page says so.</para>
/// <para><b>Which office</b>: <see cref="Host.IpAddress"/> (the LAN address the agent reports) in one of
/// <see cref="SnipeItSettings.OfficeNetworks"/>, the longest prefix winning, as a printer's network match does
/// (<c>Printer.NetworkMatch</c>). The agent's LAN address is trusted only this far: it chooses among offices the public
/// address already says the PC is at, as a home router on an office's range cannot pass that first check.</para>
/// </remarks>
public static class SnipeItOffice
{
    public static SnipeItOfficePlacement Place(Host host, PrinterSettings? printers, SnipeItSettings? snipe)
    {
        if (printers is null || printers.OfficePublicAddresses.Count == 0)
        {
            return new SnipeItOfficePlacement(SnipeItOfficeStatus.NoOfficeAddresses, null, null, null,
                "No office internet addresses are saved on the Printers page, so no PC counts as in an office.");
        }

        if (!printers.Admits(host.PublicIpAddress))
        {
            return new SnipeItOfficePlacement(SnipeItOfficeStatus.NotOnOfficeAddress, null, null, null,
                host.PublicIpAddress is null
                    ? "Its internet address is not known yet, so it is not counted as in an office."
                    : $"Its last check-in came from {host.PublicIpAddress}, which is not an office internet address.");
        }

        if (!IPAddress.TryParse(host.IpAddress, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return new SnipeItOfficePlacement(SnipeItOfficeStatus.NoMatchingNetwork, null, null, null,
                "It is on an office internet address, but its LAN address is not a known IPv4 address.");
        }

        SnipeItOfficeNetwork? best = null;
        var bestPrefix = -1;
        foreach (var entry in snipe?.OfficeNetworks ?? [])
        {
            if (IPNetwork.TryParse(entry.Network, out var network) && network.Contains(address) && network.PrefixLength > bestPrefix)
            {
                best = entry;
                bestPrefix = network.PrefixLength;
            }
        }

        return best is null
            ? new SnipeItOfficePlacement(SnipeItOfficeStatus.NoMatchingNetwork, null, null, null,
                $"It is on an office internet address, but its LAN address {host.IpAddress} is in none of Settings > Snipe-IT's office networks.")
            : new SnipeItOfficePlacement(SnipeItOfficeStatus.InOffice, best.LocationId, best.Network, best.LocationName,
                $"In the office at Snipe-IT location {best.LocationId}{(best.LocationName is null ? string.Empty : $" ({best.LocationName})")}, by network {best.Network}.");
    }
}
