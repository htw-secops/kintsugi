using System.Text.RegularExpressions;
using Kintsugi.Application.Hosts;

namespace Kintsugi.Application.SnipeIt;

/// <summary>The chassis a model is filed under, which picks the category a newly created Snipe model gets.</summary>
public enum SnipeItChassis
{
    Laptop,
    Desktop,
    Tablet,
}

/// <summary>
/// The Snipe model name, manufacturer and chassis of a PC, ported from the NinjaOne script's
/// <c>Get-FormattedComputerModelName</c>, <c>Get-ManufacturerName</c>, <c>Get-ComputerModel</c> and
/// <c>Get-ComputerType</c> as pure functions over the agent's facts (IP-1136). Snipe already holds models named this
/// way, so the rules are the script's, including its oddities, and a change here renames models across the fleet.
/// </summary>
/// <remarks>
/// PowerShell's <c>-match</c> is case-insensitive, so every pattern here is too. The one deliberate difference: a model
/// is only named when every part is known. The script wrote <c>N/A</c> for a disk it could not read, which on a flaky
/// read would have moved the asset to a different model; here an unknown part means "leave the model as it is".
/// </remarks>
public static class SnipeItModelName
{
    /// <summary>The script's common RAM sizes in GB: the actual GiB is rounded up to the next one.</summary>
    public static readonly IReadOnlyList<int> RamSizes = [2, 4, 6, 8, 12, 16, 20, 24, 32, 36, 40, 48, 64, 96, 128, 192, 256];

    /// <summary>The script's common disk sizes in GB: the system disk's GiB is rounded up to the next one.</summary>
    public static readonly IReadOnlyList<int> DiskSizes = [64, 128, 256, 512, 1000, 2000, 4000, 8000];

    /// <summary>The script's <c>$invalidModels</c>: a virtual machine is no Snipe model. Matched as a pattern, as the
    /// script did, so "VM" matches anywhere in the name.</summary>
    public static readonly IReadOnlyList<string> InvalidModels = ["Virtual Machine", "VMware Virtual Platform", "VM", "Parallels ARM Virtual Machine"];

    private const double GiB = 1024d * 1024 * 1024;
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex CoreUltra = new(@"Intel\(R\) Core\(TM\) Ultra \d+.*?(\d{2,}[HUV])", Options);
    private static readonly Regex CoreI = new(@"Intel\(R\) Core\(TM\) (i[3579])", Options);
    private static readonly Regex Sq = new(@"\b(SQ\d)\b", Options);
    private static readonly Regex Ryzen = new(@"Ryzen\s+([3579])", Options);

    /// <summary><c>&lt;model&gt; &lt;cpu&gt;/&lt;ramGB&gt;/&lt;diskGB&gt;</c>, e.g. <c>HP ProBook 440 G9 i5/16/512</c>; null when
    /// the model is a virtual machine or any part is unknown.</summary>
    public static string? Format(HardwareMachine? machine) =>
        machine is null ? null : Format(machine.Model, machine.Cpu, machine.MemoryBytes, machine.SystemDiskBytes);

    public static string? Format(string? model, string? cpu, long? memoryBytes, long? diskBytes)
    {
        var baseModel = BaseModel(model);
        if (baseModel is null || string.IsNullOrWhiteSpace(cpu) || memoryBytes is not > 0 || diskBytes is not > 0)
        {
            return null;
        }

        return $"{baseModel} {CpuIdentifier(cpu)}/{RoundUp(memoryBytes.Value / GiB, RamSizes)}/{RoundUp(diskBytes.Value / GiB, DiskSizes)}";
    }

    /// <summary>The firmware's model, trimmed, or null for none or a virtual machine.</summary>
    public static string? BaseModel(string? model)
    {
        var trimmed = model?.Trim();
        if (string.IsNullOrEmpty(trimmed) || InvalidModels.Any(invalid => Regex.IsMatch(trimmed, invalid, Options)))
        {
            return null;
        }

        return trimmed;
    }

    /// <summary>The script's CPU identifier: <c>U&lt;n&gt;</c> for Core Ultra (its regex captures the model number,
    /// so a 165U is <c>U165U</c>), <c>i3</c>-<c>i9</c>, <c>SQ1</c>-style for Surface ARM, <c>Ryzen5</c>-style, else
    /// <c>CPU</c>.</summary>
    public static string CpuIdentifier(string cpu)
    {
        var name = cpu.Trim();
        if (CoreUltra.Match(name) is { Success: true } ultra)
        {
            return "U" + ultra.Groups[1].Value;
        }

        if (CoreI.Match(name) is { Success: true } core)
        {
            return core.Groups[1].Value;
        }

        if (Sq.Match(name) is { Success: true } sq)
        {
            return sq.Groups[1].Value.ToUpperInvariant();
        }

        if (Ryzen.Match(name) is { Success: true } ryzen)
        {
            return "Ryzen" + ryzen.Groups[1].Value;
        }

        return "CPU";
    }

    /// <summary>The first common size at or above <paramref name="actual"/>; past the largest, the closest.</summary>
    public static int RoundUp(double actual, IReadOnlyList<int> sizes) =>
        sizes.FirstOrDefault(size => size >= actual) is var found && found > 0
            ? found
            : sizes.OrderBy(size => Math.Abs(size - actual)).First();

    /// <summary>The script's <c>Get-ManufacturerName</c>: the four makers' short names, anything else as WMI gives it.</summary>
    public static string? Manufacturer(string? manufacturer)
    {
        var name = manufacturer?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        if (Regex.IsMatch(name, @"Hewlett-Packard|HP Inc\.", Options))
        {
            return "HP";
        }

        if (Regex.IsMatch(name, @"Dell Inc\.", Options))
        {
            return "Dell";
        }

        if (Regex.IsMatch(name, "LENOVO", Options))
        {
            return "Lenovo";
        }

        if (Regex.IsMatch(name, "Microsoft Corporation", Options))
        {
            return "Microsoft";
        }

        return name;
    }

    /// <summary>The script's <c>Get-ComputerType</c>: a model matching a tablet pattern is a tablet, else a battery makes
    /// a laptop and none a desktop. Null when the battery could not be read: the script guessed desktop, but a
    /// wrong category on a new model would stay with every asset of that model.</summary>
    public static SnipeItChassis? Chassis(HardwareMachine? machine, IReadOnlyList<string> tabletPatterns)
    {
        var model = BaseModel(machine?.Model);
        if (model is not null && tabletPatterns.Any(p => model.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            return SnipeItChassis.Tablet;
        }

        return machine?.BatteryPresent switch
        {
            true => SnipeItChassis.Laptop,
            false => SnipeItChassis.Desktop,
            null => null,
        };
    }
}
