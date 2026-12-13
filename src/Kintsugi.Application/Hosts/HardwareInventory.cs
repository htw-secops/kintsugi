using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kintsugi.Application.Hosts;

/// <summary>
/// What a Windows PC is made of, as its agent reported it on the check-in (IP-1135): the facts the Snipe-IT sync
/// (IP-1136, IP-1137) will write, and the host page's Hardware panel shows. Mirrors the Windows agent's
/// <c>hardware_inventory::HardwareInventory</c> (<c>clients/windows-agent/src/hardware_inventory.rs</c>) field for field,
/// camelCase, pinned on both sides by one JSON vector (<c>HardwareInventoryTests.TheAgentsJsonIsRead</c> here,
/// <c>the_json_is_the_shape_the_server_reads</c> there). See <c>.claude/rules/hand-mirrored-dtos.md</c>.
/// </summary>
/// <remarks>
/// <para><b>Facts, never a formatted value.</b> The agent reports the model as the firmware gives it, the maker's PnP
/// code for a monitor and fixed words for the SIM. Turning those into a Snipe model name or a SIM sentence is the sync's
/// job, on the server, so a wording change is a deploy rather than a fleet release.</para>
/// <para><b>Every fact is optional, and absent means "the agent could not tell".</b> <see cref="Machine"/>'s
/// <c>DiskSerials</c> and <see cref="Monitors"/> are present but empty when the read worked and found none.</para>
/// <para><b>Read leniently, at the boundary</b> (<see cref="Read"/>, through <see cref="HardwareInventoryJsonConverter"/>
/// on <c>CreateHostCommand.HardwareInventory</c>): it rides on the check-in, so nothing in it may fail that check-in. A
/// value of the wrong type, a negative or absurd number, or a word outside <see cref="SimStatuses"/> is dropped; a long
/// string is cut to <see cref="MaxText"/>; the lists are capped. What survives is what is stored, so every later reader
/// (the host page, the sync) sees only checked values.</para>
/// </remarks>
public sealed record HardwareInventory(
    HardwareMachine? Machine,
    HardwareCellular? Cellular,
    IReadOnlyList<HardwareMonitor>? Monitors)
{
    /// <summary>The longest text kept in any field: a Snipe text column's 255. The agent cuts at 200
    /// (<c>hardware_inventory::MAX_TEXT</c>), below this, so a current agent's values are never cut here.</summary>
    public const int MaxText = 255;

    /// <summary>External monitors kept, as the agent's <c>MAX_MONITORS</c>.</summary>
    public const int MaxMonitors = 16;

    /// <summary>Physical disk serials kept, as the agent's <c>MAX_DISK_SERIALS</c>.</summary>
    public const int MaxDiskSerials = 16;

    /// <summary>RAM above 64 TiB is not a PC: dropped as absurd.</summary>
    public const long MaxMemoryBytes = 1L << 46;

    /// <summary>A system disk above 1 PiB is not a PC's: dropped as absurd.</summary>
    public const long MaxDiskBytes = 1L << 50;

    /// <summary>A monitor's diagonal above this is a misreported EDID, not a monitor on a desk.</summary>
    public const int MaxDiagonalInches = 120;

    /// <summary>A resolution side above this is a misreported mode (16K is 15360).</summary>
    public const int MaxPixels = 20000;

    /// <summary>The agent's <c>SIM_STATUSES</c>: <c>installed</c>, <c>notInserted</c>, <c>esimNoProfile</c>, and
    /// <c>modemDisabled</c> (cellular hardware with no working modem in Windows). Any other word is dropped, so a word a
    /// newer agent adds reads as unknown rather than failing anything.</summary>
    public static readonly IReadOnlyList<string> SimStatuses = ["installed", "notInserted", "esimNoProfile", "modemDisabled"];

    /// <summary>The agent's <c>ESIM_PROFILE_STATES</c>, from netsh's slot status.</summary>
    public static readonly IReadOnlyList<string> EsimProfileStates = ["active", "noProfile", "present", "slotEmpty"];

    /// <summary>How the inventory is stored and how it travels: camelCase, nulls left out, as the agent sends it.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>True when nothing survived: an inventory with no fact in it says nothing, and is not stored.</summary>
    [JsonIgnore]
    public bool IsEmpty => Machine is null && Cellular is null && Monitors is null;

    /// <summary>The stored form: the checked record as JSON, or null when it is empty.</summary>
    public string? ToJson() => IsEmpty ? null : JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>The inventory a host holds, from its stored text. Read through <see cref="Read"/> again rather than
    /// trusted, so a row written by an older build is held to today's rules; unreadable text is no inventory.</summary>
    public static HardwareInventory? FromStored(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return Read(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The checked inventory from whatever JSON arrived, or null when it is not an object or holds no fact.
    /// Never throws for a value inside the object.</summary>
    public static HardwareInventory? Read(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var inventory = new HardwareInventory(
            ReadMachine(Property(json, "machine")),
            ReadCellular(Property(json, "cellular")),
            Property(json, "monitors") is { ValueKind: JsonValueKind.Array } monitors
                ? monitors.EnumerateArray().Select(ReadMonitor).OfType<HardwareMonitor>().Take(MaxMonitors).ToList()
                : null);
        return inventory.IsEmpty ? null : inventory;
    }

    private static HardwareMachine? ReadMachine(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Object } m)
        {
            return null;
        }

        var machine = new HardwareMachine(
            Text(m, "manufacturer"),
            Text(m, "model"),
            Number(m, "memoryBytes", MaxMemoryBytes),
            Text(m, "cpu"),
            Number(m, "systemDiskBytes", MaxDiskBytes),
            Flag(m, "batteryPresent"),
            Flag(m, "domainJoined"),
            Property(m, "diskSerials") is { ValueKind: JsonValueKind.Array } serials
                ? serials.EnumerateArray().Select(Cut).OfType<string>().Take(MaxDiskSerials).ToList()
                : null);
        return machine == HardwareMachine.Empty ? null : machine;
    }

    private static HardwareCellular? ReadCellular(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Object } c)
        {
            return null;
        }

        var status = Text(c, "simStatus");
        var esim = Text(c, "esimProfileState");
        return new HardwareCellular(
            status is not null && SimStatuses.Contains(status) ? status : null,
            Text(c, "readyState"),
            Text(c, "iccid"),
            Text(c, "imsi"),
            Text(c, "carrier"),
            Text(c, "phoneNumber"),
            Text(c, "imei"),
            Text(c, "esimImei"),
            Text(c, "eid"),
            esim is not null && EsimProfileStates.Contains(esim) ? esim : null);
    }

    private static HardwareMonitor? ReadMonitor(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object || Text(json, "serial") is not { } serial)
        {
            // The serial is what a monitor's asset is keyed on: one without it cannot be told from another.
            return null;
        }

        return new HardwareMonitor(
            Text(json, "manufacturerCode"),
            Text(json, "model"),
            serial,
            (int?)Number(json, "diagonalInches", MaxDiagonalInches),
            (int?)Number(json, "widthPixels", MaxPixels),
            (int?)Number(json, "heightPixels", MaxPixels));
    }

    private static JsonElement? Property(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    private static string? Text(JsonElement json, string name) => Property(json, name) is { } value ? Cut(value) : null;

    /// <summary>A string, trimmed, control characters dropped and cut to <see cref="MaxText"/> without leaving half a
    /// surrogate pair; null for anything else or for nothing left.</summary>
    private static string? Cut(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = new string(value.GetString()!.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (text.Length > MaxText)
        {
            text = text[..(char.IsHighSurrogate(text[MaxText - 1]) ? MaxText - 1 : MaxText)].TrimEnd();
        }

        return text.Length == 0 ? null : text;
    }

    /// <summary>A whole number from 1 to <paramref name="max"/>; anything else (negative, zero, absurd, fractional, a
    /// string) is unknown.</summary>
    private static long? Number(JsonElement json, string name, long max) =>
        Property(json, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) && number > 0 && number <= max
            ? number
            : null;

    private static bool? Flag(JsonElement json, string name) => Property(json, name)?.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}

/// <summary>The machine half of <see cref="HardwareInventory"/>. <c>Model</c> is <c>Win32_ComputerSystem.Model</c>, or
/// <c>Win32_BIOS.Description</c> on a Lenovo. <c>DiskSerials</c> are the NVMe adapters' serials, else the SATA disks'
/// (the NinjaOne script's rule), and present only when the disks could be read.</summary>
public sealed record HardwareMachine(
    string? Manufacturer,
    string? Model,
    long? MemoryBytes,
    string? Cpu,
    long? SystemDiskBytes,
    bool? BatteryPresent,
    bool? DomainJoined,
    IReadOnlyList<string>? DiskSerials)
{
    internal static readonly HardwareMachine Empty = new(null, null, null, null, null, null, null, null);
}

/// <summary>The cellular half of <see cref="HardwareInventory"/>, present only on a PC with mobile broadband hardware.
/// <c>SimStatus</c> is one of <see cref="HardwareInventory.SimStatuses"/>; <c>ReadyState</c> is netsh's own words, for
/// the sync's sentence.</summary>
public sealed record HardwareCellular(
    string? SimStatus,
    string? ReadyState,
    string? Iccid,
    string? Imsi,
    string? Carrier,
    string? PhoneNumber,
    string? Imei,
    string? EsimImei,
    string? Eid,
    string? EsimProfileState);

/// <summary>One external monitor: the EDID's three-letter maker code, friendly name and serial, the diagonal in whole
/// inches from its image size, and its native (largest listed) resolution.</summary>
public sealed record HardwareMonitor(
    string? ManufacturerCode,
    string? Model,
    string Serial,
    int? DiagonalInches,
    int? WidthPixels,
    int? HeightPixels);

/// <summary>
/// Reads <c>CreateHostCommand.HardwareInventory</c> through <see cref="HardwareInventory.Read"/>, so a malformed value
/// inside it is dropped rather than failing the check-in that carries it (a strict reader would refuse the whole request
/// over, say, a number too large for a <c>long</c>). Writes the checked record as it is stored.
/// </summary>
public sealed class HardwareInventoryJsonConverter : JsonConverter<HardwareInventory>
{
    public override HardwareInventory? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return HardwareInventory.Read(document.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, HardwareInventory value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, HardwareInventory.JsonOptions);
}
