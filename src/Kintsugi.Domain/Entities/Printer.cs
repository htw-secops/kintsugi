using System.Net;
using System.Text.RegularExpressions;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// An office printer Kintsugi puts on Windows PCs: the queue's name, the device's address, the driver and its package,
/// the queue's defaults, and who gets it. The Windows agent fetches the printers that apply to it at each hourly
/// check-in (<c>GET /api/printers</c>) and creates, adopts or corrects the queue (<c>printers.rs</c>). Replaces the
/// NinjaOne printer script and Printer Installer Client. See "Printers" in <c>src/CLAUDE.md</c>.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Everything the agent acts on is signed, and nothing else is.</strong> <see cref="Signature"/> covers
/// <see cref="CanonicalText"/> (name, address, driver name, the driver package's SHA-256, the settings and the queues it
/// removes), made when an administrator saves, never when it is served. The agent rebuilds the same text and checks it with
/// the key it pinned at enrolment before it touches a queue, so a database edit cannot point a printer at another device
/// or another driver, or make an agent delete a queue. Who gets the printer (<see cref="Networks"/>,
/// <see cref="AssignedHostIds"/>) is not signed, as a software title's assignment is not: the worst an edit there does is
/// put a printer an administrator already approved on another PC.
/// </para>
/// <para>
/// <strong>The patterns below are the trust boundary for the agent's PowerShell.</strong> Each value reaches
/// <c>printers.ps1</c> as data, never as code, and the agent checks the same patterns again; keep both ends in step.
/// </para>
/// </remarks>
public class Printer : BaseEntity
{
    public const int MaxNameLength = 64;
    public const int MaxAddressLength = 253;
    public const int MaxDriverNameLength = 200;
    public const int MaxOfficeLength = 100;
    public const int MaxReplaces = 20;
    public const int MaxNetworks = 20;

    /// <summary>A captured print ticket is about 6 KB, most of it the base64 DEVMODE. The agent refuses anything longer.</summary>
    public const int MaxPrintDefaultsLength = 64 * 1024;

    private const string PrintSchemaFramework = "http://schemas.microsoft.com/windows/2003/08/printing/printschemaframework";

    /// <summary>The paper sizes a queue may default to: Windows' own <c>-PaperSize</c> names, as the agent passes them on.</summary>
    public static readonly IReadOnlyList<string> PaperSizes = ["A4", "A3", "A5", "Letter", "Legal"];

    /// <summary>Letters, digits, space and <c>._()+&amp;-</c>, starting with a letter or digit. Windows refuses <c>\</c>,
    /// <c>,</c> and <c>!</c> in a printer name, and a comma would also break the signed list of queues to remove.</summary>
    public static readonly Regex NamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9 ._()+&-]{0,63}$", RegexOptions.CultureInvariant);

    /// <summary>An IPv4 address or a DNS name. The queue's port is named <c>IP_&lt;address&gt;</c>.</summary>
    public static readonly Regex AddressPattern = new(@"^[A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$", RegexOptions.CultureInvariant);

    /// <summary>The Windows driver name as the package's INF declares it ("FF K529p for DocuCentre-VI C4471 PCL 6",
    /// "FF Apeos C325z/328df PCL 6").</summary>
    public static readonly Regex DriverNamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9 ._()+,&/-]{0,199}$", RegexOptions.CultureInvariant);

    /// <summary>The queue name, which is also how the agent recognises a queue already there (Printer Installer Client's or
    /// NinjaOne's, made under the same name) and adopts it rather than adding a second.</summary>
    public string Name { get; private set; } = default!;

    public string Address { get; private set; } = default!;

    public Guid DriverPackageId { get; private set; }

    public string DriverName { get; private set; } = default!;

    /// <summary>The queue's default: colour when true, grayscale when false.</summary>
    public bool Color { get; private set; }

    public PrinterDuplex Duplex { get; private set; }

    public string Paper { get; private set; } = default!;

    public PrinterSecurePrint SecurePrint { get; private set; }

    /// <summary>Queues the agent removes once this one is in place: an old name for the same device, or the printer this
    /// one replaced. Renaming a printer adds its old name here, so PCs do not keep both.</summary>
    public List<string> Replaces { get; private set; } = new();

    /// <summary>A label for people ("Brisbane"), shown on the screen and never sent to an agent.</summary>
    public string? Office { get; private set; }

    /// <summary>The office's networks, as CIDRs: a Windows PC whose last reported address is in one gets this printer, and
    /// the most specific match is made its default. Used only while <see cref="NetworksActive"/>.</summary>
    public List<string> Networks { get; private set; } = new();

    /// <summary>Whether <see cref="Networks"/> assign. Off, only <see cref="AssignedHostIds"/> do, which is how a printer is
    /// tried on a test PC before its office gets it, and how an import arrives without reaching anybody.</summary>
    public bool NetworksActive { get; private set; }

    /// <summary>PCs that get this printer wherever they are, by host id so a rename does not drop one.</summary>
    public List<Guid> AssignedHostIds { get; private set; } = new();

    /// <summary>The server's signature over <see cref="CanonicalText"/>, set on every save.</summary>
    public string? Signature { get; private set; }

    /// <summary>
    /// The queue's defaults as a print ticket captured from a queue set up by hand on the same driver
    /// (<c>(Get-PrintConfiguration -PrinterName X).PrintTicketXML</c>), or null to set only <see cref="Color"/>,
    /// <see cref="Duplex"/> and <see cref="Paper"/>. The ticket carries the driver's whole DEVMODE in
    /// <c>ns0000:PageDevmodeSnapshot</c>, which is the only way to reach a setting a driver keeps to itself: Fujifilm's
    /// Output Colour and Job Type (Secure Print) live there, and its drivers ignore the Windows colour flag that
    /// <c>Set-PrintConfiguration -Color</c> writes. The agent applies it with <c>Set-PrintConfiguration -PrintTicketXml</c>.
    /// </summary>
    public string? PrintDefaults { get; private set; }

    /// <summary>The server's signature over <see cref="PrintDefaultsCanonicalText"/>, or null with no
    /// <see cref="PrintDefaults"/>. Separate from <see cref="Signature"/> so that text stays the one every agent already
    /// checks: an agent that predates print defaults ignores both fields and keeps the printer.</summary>
    public string? PrintDefaultsSignature { get; private set; }

    public string? CreatedBy { get; private set; }

    public string? UpdatedBy { get; private set; }

    private Printer()
    {
    }

    public static Printer Create(
        string name,
        string address,
        PrinterDriverPackage driverPackage,
        string driverName,
        bool color,
        PrinterDuplex duplex,
        string paper,
        PrinterSecurePrint securePrint,
        IEnumerable<string> replaces,
        string? office,
        IEnumerable<string> networks,
        bool networksActive,
        IEnumerable<Guid> assignedHostIds,
        string? createdBy)
    {
        var printer = new Printer { CreatedBy = createdBy };
        printer.Apply(name, address, driverPackage, driverName, color, duplex, paper, securePrint, replaces, office, networks, networksActive, assignedHostIds);
        return printer;
    }

    /// <summary>Changes everything an administrator can change. A new name puts the old one in <see cref="Replaces"/>, so
    /// the agent removes the old queue once the new one is there. The caller re-signs.</summary>
    public void Update(
        string name,
        string address,
        PrinterDriverPackage driverPackage,
        string driverName,
        bool color,
        PrinterDuplex duplex,
        string paper,
        PrinterSecurePrint securePrint,
        IEnumerable<string> replaces,
        string? office,
        IEnumerable<string> networks,
        bool networksActive,
        IEnumerable<Guid> assignedHostIds,
        string? updatedBy)
    {
        var oldName = Name;
        var removes = replaces.ToList();
        if (!string.Equals(oldName, name.Trim(), StringComparison.OrdinalIgnoreCase) && !removes.Contains(oldName, StringComparer.OrdinalIgnoreCase))
        {
            removes.Add(oldName);
        }

        Apply(name, address, driverPackage, driverName, color, duplex, paper, securePrint, removes, office, networks, networksActive, assignedHostIds);
        UpdatedBy = updatedBy;
        MarkUpdated();
    }

    public void SetSignature(string? signature)
    {
        Signature = signature;
    }

    /// <summary>Sets or clears <see cref="PrintDefaults"/>. The caller re-signs.</summary>
    public void SetPrintDefaults(string? printTicket)
    {
        PrintDefaults = NormalisePrintDefaults(printTicket);
    }

    public void SetPrintDefaultsSignature(string? signature)
    {
        PrintDefaultsSignature = signature;
    }

    /// <summary>The text <see cref="PrintDefaultsSignature"/> covers; null with no <see cref="PrintDefaults"/>.</summary>
    public string? PrintDefaultsCanonicalText() =>
        PrintDefaults is null ? null : PrintDefaultsCanonicalTextFor(Name, DriverName, PrintDefaults);

    /// <summary>
    /// The exact text a printer's print-defaults signature covers, which the Windows agent rebuilds byte for byte
    /// (<c>printers::defaults_canonical_text</c>). The ticket goes in as the SHA-256 of its UTF-8 bytes; the name and driver
    /// bind it to this printer, so a database edit cannot move one printer's ticket onto another.
    /// </summary>
    public static string PrintDefaultsCanonicalTextFor(string name, string driverName, string printTicket) =>
        "kintsugi-printer-defaults-v1\n" + name + "\n" + driverName + "\n"
        + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(printTicket))).ToLowerInvariant();

    /// <summary>
    /// A print ticket as it is stored: trimmed, without a byte-order mark (PowerShell's clipboard keeps one, and
    /// <c>Set-PrintConfiguration</c> refuses it), and only a Print Schema <c>PrintTicket</c> element. Blank is none.
    /// </summary>
    public static string? NormalisePrintDefaults(string? printTicket)
    {
        var text = printTicket?.Trim().TrimStart('﻿').Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (text.Length > MaxPrintDefaultsLength)
        {
            throw new DomainException($"The print defaults are at most {MaxPrintDefaultsLength / 1024} KB; a captured print ticket is about 6 KB.");
        }

        try
        {
            using var reader = System.Xml.XmlReader.Create(
                new StringReader(text), new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
            reader.MoveToContent();
            if (reader.LocalName != "PrintTicket" || reader.NamespaceURI != PrintSchemaFramework)
            {
                throw new DomainException("The print defaults must be a print ticket: paste what (Get-PrintConfiguration -PrinterName <queue>).PrintTicketXML prints.");
            }

            while (reader.Read())
            {
            }
        }
        catch (System.Xml.XmlException ex)
        {
            throw new DomainException($"The print defaults are not well-formed XML: {ex.Message}");
        }

        return text;
    }

    /// <summary>The text <see cref="Signature"/> covers, given the SHA-256 of this printer's driver package.</summary>
    public string CanonicalText(string driverSha256) =>
        CanonicalTextFor(Name, Address, DriverName, driverSha256, Color, Duplex, Paper, SecurePrint, Replaces);

    /// <summary>
    /// The exact text a printer's signature covers, which the Windows agent rebuilds byte for byte
    /// (<c>printers::canonical_text</c>); <c>PrinterTests</c> and the agent's tests pin the same vector, so a change on
    /// one side alone makes every agent refuse every printer.
    /// </summary>
    /// <remarks>The queues to remove sort ordinally, which is what Rust's <c>sort</c> does on a <c>Vec&lt;String&gt;</c>.</remarks>
    public static string CanonicalTextFor(
        string name, string address, string driverName, string driverSha256, bool color, PrinterDuplex duplex, string paper,
        PrinterSecurePrint securePrint, IEnumerable<string> replaces) =>
        "kintsugi-printer-v1\n" + name + "\n" + address + "\n" + driverName + "\n" + driverSha256 + "\n"
        + (color ? "color" : "grayscale") + "\n" + duplex + "\n" + paper + "\n" + securePrint + "\n"
        + string.Join(",", replaces.OrderBy(r => r, StringComparer.Ordinal));

    /// <summary>The prefix length of the most specific network in <see cref="Networks"/> that holds
    /// <paramref name="address"/>, or null when none does (or networks are not active).</summary>
    public int? NetworkMatch(IPAddress address)
    {
        if (!NetworksActive)
        {
            return null;
        }

        int? best = null;
        foreach (var cidr in Networks)
        {
            if (IPNetwork.TryParse(cidr, out var network) && network.Contains(address) && (best is null || network.PrefixLength > best))
            {
                best = network.PrefixLength;
            }
        }

        return best;
    }

    /// <summary>
    /// A network as it is stored: <c>a.b.c.0/24</c>. Also accepts NinjaOne's three-octet subnet (<c>192.168.100</c>, a /24)
    /// and a bare address (a /32), so an import and a person typing both work.
    /// </summary>
    public static string NormaliseNetwork(string value)
    {
        var text = value.Trim();
        if (!text.Contains('/'))
        {
            text = text.Count(c => c == '.') == 2 ? text + ".0/24" : text + "/32";
        }

        // The typed address must be the network's own first address. Checked here rather than left to TryParse, which
        // refused host bits on .NET 8 and masks them off on later runtimes, so the rule must not rest on the runtime.
        if (!IPNetwork.TryParse(text, out var network) || network.BaseAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
            || !IPAddress.TryParse(text.Split('/')[0], out var typed) || !typed.Equals(network.BaseAddress))
        {
            throw new DomainException($"'{value}' is not an IPv4 network: write it as 192.0.2.0/24, with the network's first address.");
        }

        return network.ToString();
    }

    private void Apply(
        string name,
        string address,
        PrinterDriverPackage driverPackage,
        string driverName,
        bool color,
        PrinterDuplex duplex,
        string paper,
        PrinterSecurePrint securePrint,
        IEnumerable<string> replaces,
        string? office,
        IEnumerable<string> networks,
        bool networksActive,
        IEnumerable<Guid> assignedHostIds)
    {
        name = (name ?? string.Empty).Trim();
        address = (address ?? string.Empty).Trim();
        driverName = (driverName ?? string.Empty).Trim();

        if (!NamePattern.IsMatch(name))
        {
            throw new DomainException($"'{name}' is not a printer name Kintsugi can use: letters, digits, spaces and . _ ( ) + & - only, at most {MaxNameLength} characters.");
        }

        if (!AddressPattern.IsMatch(address))
        {
            throw new DomainException($"'{address}' is not a printer address: an IPv4 address or a DNS name.");
        }

        if (!DriverNamePattern.IsMatch(driverName))
        {
            throw new DomainException($"'{driverName}' is not a driver name Kintsugi can use: copy it exactly from the driver's INF file (letters, digits, spaces and . _ ( ) + , & / - only).");
        }

        if (!Enum.IsDefined(duplex))
        {
            throw new DomainException($"'{duplex}' is not a duplex setting.");
        }

        if (!Enum.IsDefined(securePrint))
        {
            throw new DomainException($"'{securePrint}' is not a secure print setting.");
        }

        var paperSize = PaperSizes.FirstOrDefault(p => p.Equals(paper?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new DomainException($"'{paper}' is not a paper size Kintsugi sets: {string.Join(", ", PaperSizes)}.");

        var removes = replaces.Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var badRemove = removes.FirstOrDefault(r => !NamePattern.IsMatch(r));
        if (badRemove is not null)
        {
            throw new DomainException($"'{badRemove}' is not a printer name, so it cannot be one this printer replaces.");
        }

        if (removes.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            throw new DomainException("A printer cannot replace itself.");
        }

        if (removes.Count > MaxReplaces)
        {
            throw new DomainException($"A printer can replace at most {MaxReplaces} queues.");
        }

        var cidrs = networks.Where(n => !string.IsNullOrWhiteSpace(n)).Select(NormaliseNetwork).Distinct().ToList();
        if (cidrs.Count > MaxNetworks)
        {
            throw new DomainException($"A printer can have at most {MaxNetworks} networks.");
        }

        office = string.IsNullOrWhiteSpace(office) ? null : office.Trim();
        if (office is not null && (office.Length > MaxOfficeLength || office.Any(char.IsControl)))
        {
            throw new DomainException($"The office label is at most {MaxOfficeLength} characters on one line.");
        }

        Name = name;
        Address = address;
        DriverPackageId = driverPackage.Id;
        DriverName = driverName;
        Color = color;
        Duplex = duplex;
        Paper = paperSize;
        SecurePrint = securePrint;
        Replaces = removes.OrderBy(r => r, StringComparer.Ordinal).ToList();
        Office = office;
        Networks = cidrs;
        NetworksActive = networksActive;
        AssignedHostIds = assignedHostIds.Distinct().ToList();
    }
}
