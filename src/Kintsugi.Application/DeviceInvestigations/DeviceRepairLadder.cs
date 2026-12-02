using Kintsugi.Application.DeviceHealth;
using Kintsugi.Application.DeviceReport;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.DeviceInvestigations;

/// <summary>
/// What Kintsugi tries, in order, to stop an Unstable device crashing before it tells anybody (IP-1026). Each
/// investigation is one step; the next opens only when the device is still crashing after the last step's fix has had
/// time to take effect. A person is told (the investigation is <see cref="DeviceInvestigation.Escalated"/>) only when the
/// hardware names a failing part, or every step has been tried.
/// </summary>
/// <remarks>
/// Pure. The steps are the fixed words a Windows agent knows (<see cref="LogCollection"/>'s actions); macOS and Linux
/// agents have none, so their devices are escalated at once, as every investigation was before the ladder. See "The
/// repair ladder" in <c>src/CLAUDE.md</c>.
/// </remarks>
public static class DeviceRepairLadder
{
    /// <summary>A ladder this old is over: a device that stayed well for two months and crashes again starts at step 1.</summary>
    public static readonly TimeSpan Memory = TimeSpan.FromDays(60);

    /// <summary>A device still crashing after it was escalated is looked at again, and reported again, at most this often.</summary>
    public static readonly TimeSpan EscalationRepeat = TimeSpan.FromDays(7);

    /// <summary>A battery this worn that a shutdown happened on is the battery's fault, the analyzer's own threshold.</summary>
    public const int WornBatteryPercent = 40;

    /// <param name="Done">What the step did, as a clause after "it".</param>
    public sealed record Step(int Rung, string Name, string Done);

    /// <summary>The maker's newest BIOS, when Windows Update has not offered it yet: between Windows Update's own driver
    /// and firmware updates and the system repair, because a BIOS fixes processor and PCIe errors often enough to try first.</summary>
    public const int MakerBiosRung = 2;

    public static readonly IReadOnlyList<Step> Steps =
    [
        new(1, "Driver and firmware updates", "installed the driver and firmware updates Windows Update offered"),
        new(MakerBiosRung, "Maker BIOS update", "made sure the BIOS is the maker's newest"),
        new(3, "System repair", "repaired Windows' system files (DISM and SFC) and scanned the disk"),
        new(4, "In-place repair install", "reinstalled Windows over itself, keeping apps and files"),
    ];

    /// <summary>How long after a step was reported before crashes count against it: the time its fix needs to be in
    /// effect. The first three finish at the person's next restart, which the restart policy's default deadline puts within
    /// three days; a repair install first downloads a 7 GB ISO and runs setup for an hour or two.</summary>
    public static TimeSpan Settle(int rung) => rung >= 4 ? TimeSpan.FromDays(7) : TimeSpan.FromDays(3);

    /// <summary>The fixes one step asks a Windows agent for. Step 1 is whatever Settings > Device Investigation turns on;
    /// the maker BIOS step only when its switch is on and <c>IMakerBiosPackages.PrepareAsync</c> has a package for the device
    /// (<paramref name="makerBiosReady"/>), which only the investigation pass can find out.</summary>
    public static IReadOnlyList<string> Actions(int rung, DeviceInvestigationSettings settings, bool makerBiosReady = false) => rung switch
    {
        1 => settings.Fixes,
        MakerBiosRung => settings.InstallMakerBios && makerBiosReady ? [LogCollection.MakerBiosAction] : [],
        3 => [LogCollection.SystemRepairAction],
        4 => [LogCollection.RepairInstallAction],
        _ => [],
    };

    public static Step? StepAt(int rung) => Steps.FirstOrDefault(s => s.Rung == rung);

    /// <summary>
    /// Whether to open an investigation now for a device that is Unstable, and which step it would be: null to wait,
    /// otherwise a step number before <see cref="ForPlatform"/> passes over empty steps (one past the last means none left).
    /// </summary>
    /// <remarks>
    /// Crashes count only after the last step's <see cref="Settle"/> time (after its report, once escalated), never the ones
    /// that made the device Unstable in the first place: a fatal hardware error keeps a device Unstable for 30 days, and
    /// counting it again would climb the ladder over a device the first step had already fixed.
    /// </remarks>
    public static int? NextRung(DeviceInvestigation? latest, IReadOnlyList<HealthEventRecord> events, DateTimeOffset now)
    {
        if (latest is null || latest.OpenedUtc <= now - Memory)
        {
            return 1;
        }

        if (latest.ReportedUtc is not { } reported || (latest.Escalated && now < latest.OpenedUtc + EscalationRepeat))
        {
            return null;
        }

        var watchFrom = latest.Escalated ? reported : reported + Settle(latest.Rung);
        var since = events.Where(e => e.HostId == latest.HostId && e.OccurredUtc > watchFrom);
        if (HostHealthAssessor.Assess(latest.HostId, since, now).Health != HostHealth.Unstable)
        {
            return null;
        }

        // Step 0 asked for nothing: once escalated, the ladder is used up; before the ladder existed, start it.
        return latest.Rung == 0 ? (latest.Escalated ? Steps.Count + 1 : 1) : latest.Rung + 1;
    }

    /// <summary>The step a device on this platform actually gets: a step with nothing to ask (device updates switched off, no
    /// maker BIOS for it) is passed over, not spent, and 0 when none is left or the agent has no fixes.</summary>
    public static int ForPlatform(int rung, bool windows, DeviceInvestigationSettings settings, bool makerBiosReady = false)
    {
        if (!windows)
        {
            return 0;
        }

        while (rung <= Steps.Count && Actions(rung, settings, makerBiosReady).Count == 0)
        {
            rung++;
        }

        return rung <= Steps.Count ? rung : 0;
    }

    /// <summary>Why a person must step in, or null while the ladder still has something to try.</summary>
    public static string? EscalationReason(DeviceReportDto report, int rung, string platform, DeviceInvestigationSettings settings)
    {
        if (FailingPart(report) is { } part)
        {
            return part;
        }

        if (platform != "Windows")
        {
            return $"Kintsugi has no automatic repairs for {(platform == "Unknown" ? "this kind of" : platform)} devices, so a person needs to look at it.";
        }

        if (rung != 0)
        {
            return null;
        }

        // The maker BIOS step is named only where it holds now: the switch is on and the BIOS is the maker's newest,
        // whether Kintsugi installed it or it already was. A BIOS still behind is not claimed.
        var biosCurrent = settings.InstallMakerBios && report.Hardware?.Bios.Verdict == "Current";
        var tried = Steps.Where(s => Actions(s.Rung, settings, makerBiosReady: biosCurrent).Count > 0).Select(s => s.Done).ToList();
        return tried.Count == 0
            ? "Every automatic repair is switched off in Settings > Device Investigation, so a person needs to look at it."
            : $"It is still crashing after every repair Kintsugi can make: it {Join(tried)}. It needs repair or replacement.";
    }

    /// <summary>A part the hardware check says is failing, which no software step can fix: the disk, the memory, a worn
    /// battery that a shutdown happened on. Processor and PCIe errors are not here: a BIOS or driver update fixes those
    /// often enough that the ladder tries first.</summary>
    public static string? FailingPart(DeviceReportDto report)
    {
        if (report.Hardware?.Facts is not { } facts)
        {
            return null;
        }

        var disk = (facts.Disks ?? []).FirstOrDefault(d =>
            d.Health is "Warning" or "Unhealthy" || d.ReadErrorsUncorrected > 0 || d.WriteErrorsUncorrected > 0 || d.WearPercent >= 90);
        if (disk is not null)
        {
            var details = new[]
            {
                disk.Health is "Warning" or "Unhealthy" ? $"Windows rates its health {disk.Health}" : null,
                disk.ReadErrorsUncorrected > 0 ? $"{disk.ReadErrorsUncorrected} uncorrected read errors" : null,
                disk.WriteErrorsUncorrected > 0 ? $"{disk.WriteErrorsUncorrected} uncorrected write errors" : null,
                disk.WearPercent >= 90 ? $"{disk.WearPercent:0}% worn" : null,
            }.OfType<string>();
            return $"The disk ({disk.Name ?? "the system disk"}) is failing: {string.Join(", ", details)}. Back it up and replace the disk.";
        }

        var memory = (facts.FatalErrors ?? []).SelectMany(e => e.Sections ?? []).FirstOrDefault(s => s.Kind == "memory");
        if (memory is not null)
        {
            var named = string.Join(", ", new[] { memory.Fru, memory.Detail }.Where(t => !string.IsNullOrWhiteSpace(t)));
            return $"A fatal hardware error names the memory{(named.Length > 0 ? $" ({named})" : "")}. Replace the memory, or the board where it is soldered.";
        }

        if (facts.MemoryTest is { Passed: false })
        {
            return "Windows Memory Diagnostic found memory errors. Replace the memory, or the board where it is soldered.";
        }

        var onBattery = (facts.Shutdowns ?? []).Count(s => s.OnAc == false);
        if (facts.Battery?.WearPercent is >= WornBatteryPercent and var wear && onBattery > 0)
        {
            return $"The battery holds {wear}% less than when new, and {onBattery} shutdown{(onBattery == 1 ? "" : "s")} happened on battery. Replace the battery.";
        }

        return null;
    }

    private static string Join(IReadOnlyList<string> parts) => parts.Count switch
    {
        1 => parts[0],
        2 => $"{parts[0]} and {parts[1]}",
        _ => $"{string.Join(", ", parts.Take(parts.Count - 1))}, and {parts[^1]}",
    };
}
