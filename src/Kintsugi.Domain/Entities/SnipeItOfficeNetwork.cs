using System.Globalization;
using System.Net;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One office LAN network and the Snipe-IT location a monitor seen on it is checked out to (IP-1137), held in
/// <see cref="SnipeItSettings.OfficeNetworks"/>. <see cref="Network"/> is stored as <see cref="Printer.NormaliseNetwork"/>
/// stores a printer's; <see cref="LocationName"/> is only a label for the page and the host page, copied from Snipe's
/// list when the location was picked, and never sent to Snipe.
/// </summary>
public sealed record SnipeItOfficeNetwork(string Network, int LocationId, string? LocationName = null)
{
    /// <summary>Address, then prefix length, so the table reads in network order.</summary>
    public static (uint Address, int Prefix) SortKey(string network)
    {
        if (!IPNetwork.TryParse(network, out var parsed))
        {
            return (uint.MaxValue, 0);
        }

        var bytes = parsed.BaseAddress.GetAddressBytes();
        return (bytes.Length == 4 ? (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]) : uint.MaxValue, parsed.PrefixLength);
    }
}

/// <summary>A pasted line the parser would not take, and why.</summary>
public sealed record SnipeItRefusedLine(int LineNumber, string Line, string Reason);

/// <summary>What a bulk paste of office networks parsed into: the entries it took and the lines it refused.</summary>
public sealed record SnipeItOfficeNetworkPaste(IReadOnlyList<SnipeItOfficeNetwork> Networks, IReadOnlyList<SnipeItRefusedLine> Refused);

/// <summary>
/// Reads a bulk paste of <c>network = location id</c> lines for Settings > Snipe-IT's office networks (IP-1137). Pure: it
/// saves nothing, and the page adds what it took to the table, which is then saved like any other edit.
/// </summary>
/// <remarks>
/// <para>The organisation this was built for had 53 office networks hard-coded in the NinjaOne script being replaced, as
/// a PowerShell hashtable of regular expressions (<c>"^192\.0\.2\." = 12  # Office name</c>). So a line in that form
/// is read too: quotes, a leading <c>^</c>, backslashes and a trailing dot are dropped, leaving the script's three-octet
/// subnet, which <see cref="Printer.NormaliseNetwork"/> reads as a /24. A trailing <c># comment</c> becomes the location's
/// label. Every other form a printer's network takes works as well: <c>192.0.2.0/24</c>, or a bare address (a /32).</para>
/// <para>Every line that is neither blank nor a comment is either taken or refused with its reason, never skipped
/// silently: a paste of 53 lines that quietly lost three would check those offices' monitors out nowhere.</para>
/// </remarks>
public static class SnipeItOfficeNetworkParser
{
    /// <summary>Lines read from one paste. A paste of more has the rest refused.</summary>
    public const int MaxLines = 2000;

    /// <summary>
    /// <see cref="Printer.NormaliseNetwork"/>, but only for an address written with all its dots (or the script's three
    /// octets): <see cref="IPAddress.Parse(string)"/> reads <c>10.1</c> as <c>10.0.0.1</c>, so a two-octet regex from the
    /// script's table would otherwise become a /32 nobody meant.
    /// </summary>
    public static string Normalise(string value)
    {
        var address = (value ?? string.Empty).Trim().Split('/')[0];
        if (address.Count(c => c == '.') is not (2 or 3))
        {
            throw new DomainException($"'{value}' is not an IPv4 network: write it as 192.0.2.0/24, with the network's first address.");
        }

        return Printer.NormaliseNetwork(value!);
    }

    public static SnipeItOfficeNetworkPaste Parse(string? text)
    {
        var networks = new List<SnipeItOfficeNetwork>();
        var refused = new List<SnipeItRefusedLine>();
        var lineOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var lines = (text ?? string.Empty).Replace("\r\n", "\n").Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var number = i + 1;
            var raw = lines[i];
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var shown = line.Length > 200 ? line[..200] : line;
            if (number > MaxLines)
            {
                refused.Add(new SnipeItRefusedLine(number, shown, $"Only the first {MaxLines} lines of a paste are read."));
                continue;
            }

            var equals = line.IndexOf('=');
            if (equals < 0)
            {
                refused.Add(new SnipeItRefusedLine(number, shown, "No '=': write it as network = location id."));
                continue;
            }

            var right = line[(equals + 1)..];
            string? label = null;
            var hash = right.IndexOf('#');
            if (hash >= 0)
            {
                label = right[(hash + 1)..].Trim();
                right = right[..hash];
            }

            right = right.Trim().TrimEnd(';', ',').Trim();
            if (!int.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var location) || location <= 0)
            {
                refused.Add(new SnipeItRefusedLine(number, shown,
                    $"'{right}' is not a Snipe-IT location id: it must be a whole number above zero."));
                continue;
            }

            var left = line[..equals].Trim().Trim('"', '\'').Trim();
            left = left.TrimStart('^').Replace("\\", string.Empty, StringComparison.Ordinal).TrimEnd('$').TrimEnd('.');
            string network;
            try
            {
                network = Normalise(left);
            }
            catch (DomainException ex)
            {
                refused.Add(new SnipeItRefusedLine(number, shown, ex.Message));
                continue;
            }

            if (lineOf.TryGetValue(network, out var first))
            {
                refused.Add(new SnipeItRefusedLine(number, shown, $"{network} is already on line {first}."));
                continue;
            }

            lineOf[network] = number;
            networks.Add(new SnipeItOfficeNetwork(network, location, string.IsNullOrWhiteSpace(label) ? null : label));
        }

        return new SnipeItOfficeNetworkPaste(networks, refused);
    }
}
