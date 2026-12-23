using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.FalconRepair;

/// <summary>
/// Whether a Windows failure is "Windows' repair install rolled back on a CrowdStrike driver": the text names one of Falcon's
/// kernel drivers and error 0xC1900101. When it is, the host shows "Repair blocked by CrowdStrike" and the button.
/// Nothing here starts a route: only a person's click does.
/// </summary>
public static class FalconRepairTrigger
{
    public static readonly IReadOnlyList<string> Drivers = ["CSBoot", "CSDeviceControl", "CSFirmwareAnalysis", "CSAgent"];

    public const string ErrorCode = "0xC1900101";

    public static bool Matches(string? text) =>
        !string.IsNullOrEmpty(text)
        && text.Contains(ErrorCode, StringComparison.OrdinalIgnoreCase)
        && Drivers.Any(d => text.Contains(d, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether any of the host's outstanding operating-system failures matches.</summary>
    public static bool Matches(IEnumerable<PatchFailure> outstanding) =>
        outstanding.Any(f => OperatingSystemUpdateFailure.IsOperatingSystem(f.ApplicationName) && Matches(f.Details));
}
