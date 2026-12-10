using System.Globalization;
using System.Text.RegularExpressions;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.SnipeIt;

/// <summary>
/// The facts this server can write into a Snipe-IT custom field, and the words each is written as. The keys are what
/// <see cref="SnipeItSettings.FieldMap"/> stores and what the settings page offers; the wording is the NinjaOne
/// script's ("Snipe bitbucket", <c>Get-CustomFields</c>), so a field that script wrote reads the same after the move and
/// the first real run changes only what really changed.
/// </summary>
/// <remarks>
/// <para><b>Unknown is never written.</b> A fact the agent could not read this time (a part missing from the inventory,
/// a host value never reported, <c>unknown</c> disk encryption) is null here, and the sync leaves the Snipe field as it
/// is: the inventory is replaced whole on every report (IP-1135), so a flaky WMI read must not clear a field. The script
/// skipped a blank value for the same reason.</para>
/// <para><b>Deliberate differences from the script.</b> Storage is the system disk's size, not the sum of every physical
/// disk (the agent reports the one the model name uses). Last synced is the inventory's report time in UTC, written as
/// gwtools' <c>jamf_snipe_sync</c> writes the Macs' (<c>2026-12-10 05:00 UTC</c>), not the PC's local clock. Disk
/// encryption comes from the agent's four words, not manage-bde's output, so "Fully Encrypted" becomes "Encrypted
/// (On)".</para>
/// </remarks>
public static class SnipeItFacts
{
    public const string Ram = "ram";
    public const string Cpu = "cpu";
    public const string Storage = "storage";
    public const string DiskSerials = "diskSerials";
    public const string DomainJoined = "domainJoined";
    public const string OperatingSystem = "os";
    public const string IpAddress = "ipAddress";
    public const string LastLoggedInUser = "lastLoggedInUser";
    public const string DiskEncryption = "diskEncryption";
    public const string SimStatus = "simStatus";
    public const string SimIccid = "simIccid";
    public const string SimImsi = "simImsi";
    public const string SimCarrier = "simCarrier";
    public const string SimPhoneNumber = "simPhoneNumber";
    public const string SimImei = "simImei";
    public const string EsimImei = "esimImei";
    public const string SimEid = "simEid";
    public const string EsimProfileState = "esimProfileState";

    /// <summary>The inventory's report time. Excluded from the change breaker: it moves on every report.</summary>
    public const string LastSynced = "lastSynced";

    /// <summary>Every fact, in the order the settings page lists them, with its label.</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> All =
    [
        (Ram, "RAM"),
        (Cpu, "CPU"),
        (Storage, "Storage"),
        (DiskSerials, "Disk serials"),
        (DomainJoined, "Domain joined"),
        (OperatingSystem, "Operating system"),
        (IpAddress, "LAN IP address"),
        (LastLoggedInUser, "Last logged-in user"),
        (DiskEncryption, "Disk encryption"),
        (SimStatus, "SIM status"),
        (SimIccid, "SIM ICCID"),
        (SimImsi, "SIM IMSI"),
        (SimCarrier, "SIM carrier"),
        (SimPhoneNumber, "SIM phone number"),
        (SimImei, "IMEI"),
        (EsimImei, "eSIM IMEI"),
        (SimEid, "eSIM EID"),
        (EsimProfileState, "eSIM profile state"),
        (LastSynced, "Last synced"),
    ];

    public static readonly IReadOnlySet<string> Keys = All.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);

    public static string LabelOf(string key) => All.FirstOrDefault(f => f.Key == key).Label ?? key;

    private const double GiB = 1024d * 1024 * 1024;

    private static readonly Regex OsNoise = new(@"Microsoft|\(R\)|\(TM\)|®|™", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Spaces = new(@"\s{2,}", RegexOptions.CultureInvariant);

    /// <summary>The value <paramref name="fact"/> is written as for this host, or null when it is unknown and must not
    /// be written.</summary>
    public static string? ValueOf(string fact, Host host, HardwareInventory inventory, DateTimeOffset? reportedUtc)
    {
        var machine = inventory.Machine;
        var cellular = inventory.Cellular;
        var value = fact switch
        {
            Ram => machine?.MemoryBytes is { } ram ? $"{Math.Round(ram / GiB, MidpointRounding.AwayFromZero):0} GB" : null,
            Cpu => machine?.Cpu,
            Storage => machine?.SystemDiskBytes is { } disk ? $"{Math.Round(disk / GiB, MidpointRounding.AwayFromZero):0} GB" : null,
            // An empty list is a real answer (read, none found), but there is nothing to write for it, and the script
            // skipped a blank value too.
            DiskSerials => machine?.DiskSerials is { Count: > 0 } serials ? string.Join(", ", serials) : null,
            DomainJoined => machine?.DomainJoined switch { true => "Yes", false => "No", null => null },
            OperatingSystem => CleanOperatingSystem(host.OperatingSystem),
            IpAddress => host.IpAddress,
            LastLoggedInUser => host.LastLoggedInUser,
            DiskEncryption => host.DiskEncryption switch
            {
                "on" => "Encrypted (On)",
                "off" => "BitLocker Off",
                // manage-bde prints "Protection Off" for suspended protection, which the script wrote as "BitLocker Off".
                "suspended" => "BitLocker Off (suspended)",
                _ => null,
            },
            SimStatus => cellular is null ? null : SimStatusSentence(cellular),
            SimIccid => cellular?.Iccid,
            SimImsi => cellular?.Imsi,
            SimCarrier => cellular?.Carrier,
            // The script's words for a SIM with no number on it; only for a PC that has cellular hardware at all.
            SimPhoneNumber => cellular is null ? null : cellular.PhoneNumber ?? "Not Provisioned on SIM",
            SimImei => cellular?.Imei,
            EsimImei => cellular?.EsimImei,
            SimEid => cellular?.Eid,
            EsimProfileState => cellular?.EsimProfileState switch
            {
                "active" => "eSIM profile active",
                "noProfile" => "eSIM present, no profile",
                "present" => "eSIM present",
                "slotEmpty" => "slot empty",
                _ => null,
            },
            LastSynced => reportedUtc?.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
            _ => null,
        };

        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>The script's <c>Get-SimStatus</c>, from the agent's word. The "Yes - " / "No - " prefixes are kept: Snipe
    /// views and reports key on them.</summary>
    public static string? SimStatusSentence(HardwareCellular cellular) => cellular.SimStatus switch
    {
        "installed" => cellular.Carrier is { } carrier ? $"Yes - SIM Installed ({carrier})" : "Yes - SIM Installed",
        "esimNoProfile" => "No - eSIM present, no profile downloaded",
        "notInserted" => cellular.ReadyState is { } ready ? $"No - SIM Not Inserted ({ready})" : "No - SIM Not Inserted",
        "modemDisabled" => "Hardware Present (Disabled in Windows or Driver Error)",
        _ => null,
    };

    /// <summary>The script's <c>Get-OSInfo</c> clean-up: "Microsoft", ® and ™ dropped, spaces collapsed.</summary>
    public static string? CleanOperatingSystem(string? os) =>
        os is null ? null : Spaces.Replace(OsNoise.Replace(os, string.Empty), " ").Trim() is { Length: > 0 } clean ? clean : null;
}
