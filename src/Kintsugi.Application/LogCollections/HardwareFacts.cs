using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kintsugi.Application.LogCollections;

/// <summary>
/// What a Windows agent found about the machine itself when an automatic investigation asked it to
/// (<c>LogCollection.HardwareCheck</c>): the hardware, the decoded fatal-error records, the power source at each
/// shutdown, the battery, the disks, the memory test, the device updates Windows Update offers, and what it did about
/// them. Mirrors <c>clients/windows-agent/src/hardware_check.rs</c> by hand; see <c>.claude/rules/hand-mirrored-dtos.md</c>.
/// </summary>
/// <remarks>
/// Every field is optional: each part of the agent's check is best-effort, and an older agent sends nothing at all. Like
/// the log itself, what is kept is a fresh copy built from these fields with every text and list cut to a limit
/// (<see cref="Sanitise"/>), never the bytes that arrived.
/// </remarks>
public record HardwareFacts(
    HardwareMachine? Machine = null,
    IReadOnlyList<HardwareFatalError>? FatalErrors = null,
    IReadOnlyList<HardwareShutdown>? Shutdowns = null,
    HardwareBattery? Battery = null,
    IReadOnlyList<HardwareDisk>? Disks = null,
    HardwareMemoryTest? MemoryTest = null,
    HardwareDeviceUpdates? DeviceUpdates = null,
    IReadOnlyList<HardwareAction>? Actions = null)
{
    private const int MaxText = 200;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>The agent's <c>hardware</c> object rebuilt from the fields this server knows, or null when it is absent,
    /// not an object, or not in the expected shape (the log is still kept: the facts are an addition to it).</summary>
    public static string? Sanitise(JsonElement? uploaded)
    {
        if (uploaded is not { ValueKind: JsonValueKind.Object } element)
        {
            return null;
        }

        try
        {
            var facts = element.Deserialize<HardwareFacts>(Options);
            return facts is null ? null : JsonSerializer.Serialize(facts.Cleaned(), Options);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    public static HardwareFacts? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<HardwareFacts>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private HardwareFacts Cleaned() => new(
        Machine is { } m ? new HardwareMachine(Cut(m.Manufacturer), Cut(m.Model), Cut(m.Sku), Cut(m.Board), Cut(m.BiosVersion), Cut(m.BiosDate)) : null,
        Cap(FatalErrors, 50)?.Select(e => e with
        {
            Notify = Cut(e.Notify),
            Sections = Cap(e.Sections, 16)?.Select(s => new HardwareErrorSection(Cut(s.Kind), Cut(s.Severity), Cut(s.Fru), Cut(s.Detail))).ToList(),
        }).ToList(),
        Cap(Shutdowns, 100),
        Battery,
        Cap(Disks, 16)?.Select(d => d with { Name = Cut(d.Name), Bus = Cut(d.Bus), Health = Cut(d.Health), Operational = Cut(d.Operational) }).ToList(),
        MemoryTest,
        DeviceUpdates is { } u
            ? new HardwareDeviceUpdates(
                Cap(u.Offered, 50)?.Select(o => new HardwareOfferedUpdate(Cut(o.Title), Cut(o.UpdateId), Cut(o.DriverClass))).ToList(),
                u.PendingRestart,
                Cap(u.LastInstalled, 10)?.Select(i => i with { Title = Cut(i.Title) }).ToList())
            : null,
        Cap(Actions, 10)?.Select(a => new HardwareAction(Cut(a.Action), Cut(a.Outcome), Cut(a.Detail))).ToList());

    private static string? Cut(string? text)
    {
        var value = text?.Trim();
        return string.IsNullOrEmpty(value) ? null : value.Length <= MaxText ? value : value[..MaxText] + "…";
    }

    private static IReadOnlyList<T>? Cap<T>(IReadOnlyList<T>? list, int max) => list is null ? null : list.Count <= max ? list : list.Take(max).ToList();
}

/// <param name="Board">HP's baseboard product (<c>8DEA</c>), Lenovo's four-character machine type, Dell's system SKU: what
/// each maker's BIOS catalog is keyed on.</param>
public record HardwareMachine(string? Manufacturer, string? Model, string? Sku, string? Board, string? BiosVersion, string? BiosDate);

/// <param name="Notify">How Windows learned of the error: "MCE", "CMC", "NMI", "PCIe", "BOOT" (found in a record left by
/// the previous boot), "INIT" or "other".</param>
public record HardwareFatalError(DateTimeOffset? OccurredUtc, string? Notify, IReadOnlyList<HardwareErrorSection>? Sections);

/// <param name="Kind">"processor", "memory", "pcie", "firmware-crashlog" (a reference to the processor firmware's own crash
/// log, which Intel's recent laptops write after a hang or hard power-off) or "other".</param>
public record HardwareErrorSection(string? Kind, string? Severity, string? Fru, string? Detail);

/// <param name="OnAc">The power source at the last change before the shutdown: false is on battery, null is unknown.</param>
public record HardwareShutdown(DateTimeOffset? OccurredUtc, bool? OnAc, double? ChargePercent);

public record HardwareBattery(double? DesignMwh, double? FullChargeMwh, int? CycleCount)
{
    /// <summary>How much of its design capacity the battery has lost, in percent, or null when either figure is missing.
    /// Written for the page; ignored when read back, since it is worked out.</summary>
    public int? WearPercent => DesignMwh is > 0 && FullChargeMwh is >= 0
        ? (int)Math.Round(Math.Max(0, 100 - FullChargeMwh.Value * 100 / DesignMwh.Value))
        : null;
}

public record HardwareDisk(
    string? Name, string? Bus, string? Health, string? Operational, double? WearPercent, double? TemperatureC,
    long? ReadErrorsUncorrected, long? WriteErrorsUncorrected, long? PowerOnHours);

/// <param name="Passed">The last Windows Memory Diagnostic result: false is errors found.</param>
public record HardwareMemoryTest(DateTimeOffset? ScheduledUtc, DateTimeOffset? LastRunUtc, bool? Passed);

public record HardwareDeviceUpdates(IReadOnlyList<HardwareOfferedUpdate>? Offered, bool? PendingRestart, IReadOnlyList<HardwareInstalledUpdate>? LastInstalled);

public record HardwareOfferedUpdate(string? Title, string? UpdateId, string? DriverClass);

public record HardwareInstalledUpdate(string? Title, DateTimeOffset? Utc);

/// <param name="Action">"memory-test" or "device-updates".</param>
/// <param name="Outcome">"done", "skipped" or "failed".</param>
public record HardwareAction(string? Action, string? Outcome, string? Detail);
