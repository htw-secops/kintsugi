using System.Net;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton: HTW's own internet addresses, which a PC must be reaching the server from before an office printer's
/// network can match it.
/// </summary>
/// <remarks>
/// A printer's network is an office's LAN subnet, and a subnet alone cannot tell an office from a home whose router
/// happens to use the same range: on the day networks were switched on, four PCs at home on an office's /24 were being
/// served that office's printer, and made it their default. Every HTW office reaches the internet through a handful of
/// addresses (the FortiGate's, and the few offices that break out locally), so "is this PC coming from one of ours" is
/// the check that separates the two. The NinjaOne Snipe script made the same check before syncing a monitor.
/// Empty means no check, as before this existed, so deploying it changes nothing until the addresses are entered.
/// The addresses go in through the Printers page and never into this public repository.
/// </remarks>
public class PrinterSettings : BaseEntity
{
    public const int MaxOfficeAddresses = 50;

    /// <summary>Each an IPv4 network as <see cref="Printer.NormaliseNetwork"/> stores one; a single address is its /32.</summary>
    public List<string> OfficePublicAddresses { get; private set; } = new();

    private PrinterSettings()
    {
    }

    public static PrinterSettings Create(IEnumerable<string> officePublicAddresses)
    {
        var settings = new PrinterSettings();
        settings.Apply(officePublicAddresses);
        return settings;
    }

    public void Update(IEnumerable<string> officePublicAddresses)
    {
        Apply(officePublicAddresses);
        MarkUpdated();
    }

    /// <summary>
    /// Whether a PC whose check-in came from <paramref name="publicIpAddress"/> may be matched by a printer's network.
    /// Always, when no addresses are set. Never, when they are and the PC's address is unknown or not among them.
    /// </summary>
    public bool Admits(string? publicIpAddress)
    {
        if (OfficePublicAddresses.Count == 0)
        {
            return true;
        }

        if (!IPAddress.TryParse(publicIpAddress, out var address))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return OfficePublicAddresses.Any(cidr => IPNetwork.TryParse(cidr, out var network) && network.Contains(address));
    }

    private void Apply(IEnumerable<string> officePublicAddresses)
    {
        var normalised = officePublicAddresses
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(Printer.NormaliseNetwork)
            .Distinct()
            .ToList();

        if (normalised.Count > MaxOfficeAddresses)
        {
            throw new DomainException($"At most {MaxOfficeAddresses} office addresses.");
        }

        OfficePublicAddresses = normalised;
    }
}
