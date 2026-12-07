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

    public sealed record Step(int Rung, string Name);

    /// <summary>The maker's newest BIOS, when Windows Update has not offered it yet: between Windows Update's own driver
    /// and firmware updates and the system repair, because a BIOS fixes processor and PCIe errors often enough to try first.</summary>
    public const int MakerBiosRung = 2;

    public static readonly IReadOnlyList<Step> Steps =
    [
        new(1, "Driver and firmware updates"),
        new(MakerBiosRung, "Maker BIOS update"),
        new(3, "System repair"),
        new(4, "In-place repair install"),
    ];

    /// <summary>How long after a step was reported before crashes count against it: the time its fix needs to be in
    /// effect. The first three finish at the person's next restart, which the restart policy's default deadline puts within
    /// three days; a repair install first downloads a 7 GB ISO and runs setup for an hour or two.</summary>
    public static TimeSpan Settle(int rung) => rung >= 4 ? TimeSpan.FromDays(7) : TimeSpan.FromDays(3);

    /// <summary>The fixes one step asks a Windows agent for, each behind its own switch in Settings > Device Investigation.
    /// A step switched off asks for nothing, and <see cref="ForPlatform"/> passes over it. The maker BIOS step also needs a
    /// package ready for the device, which only the investigation pass can find out (<see cref="ForPlatform"/>'s
    /// <c>makerBiosReady</c>), so here it is only its switch, which is what the alert's "switched off" reads.</summary>
    public static IReadOnlyList<string> Actions(int rung, DeviceInvestigationSettings settings) => rung switch
    {
        1 => settings.Fixes,
        MakerBiosRung when settings.InstallMakerBios => [LogCollection.MakerBiosAction],
        3 when settings.RepairSystemFiles => [LogCollection.SystemRepairAction],
        4 when settings.ReinstallWindows => [LogCollection.RepairInstallAction],
        _ => [],
    };

    public static Step? StepAt(int rung) => Steps.FirstOrDefault(s => s.Rung == rung);

    /// <summary>How many times a step the device could not run (deferred on battery, or never reported) is asked for before
    /// the ladder moves on without it. The alert then says it could not run, never that it did.</summary>
    public const int MaxAttempts = 3;

    /// <summary>A step to ask for, and which try at it this is.</summary>
    public readonly record struct Next(int Rung, int Attempt);

    /// <summary>
    /// Whether to open an investigation now for a device that is Unstable, and which step it would be: null to wait,
    /// otherwise a step number before <see cref="ForPlatform"/> passes over empty steps (one past the last means none left).
    /// </summary>
    /// <remarks>
    /// Crashes count only after the last step's <see cref="Settle"/> time (after its report, once escalated), never the ones
    /// that made the device Unstable in the first place: a fatal hardware error keeps a device Unstable for 30 days, and
    /// counting it again would climb the ladder over a device the first step had already fixed. A step that did not run
    /// (<see cref="DeviceInvestigation.StepRan"/>) is asked again, up to <see cref="MaxAttempts"/> tries, with no settle time,
    /// since nothing it did has to take effect.
    /// </remarks>
    public static Next? NextRung(DeviceInvestigation? latest, IReadOnlyList<HealthEventRecord> events, DateTimeOffset now)
    {
        if (latest is null || latest.OpenedUtc <= now - Memory)
        {
            return new Next(1, 1);
        }

        if (latest.ReportedUtc is not { } reported || (latest.Escalated && now < latest.OpenedUtc + EscalationRepeat))
        {
            return null;
        }

        var ran = latest.Rung == 0 || latest.StepRan;
        var watchFrom = latest.Escalated || !ran ? reported : reported + Settle(latest.Rung);
        var since = events.Where(e => e.HostId == latest.HostId && e.OccurredUtc > watchFrom);
        if (HostHealthAssessor.Assess(latest.HostId, since, now).Health != HostHealth.Unstable)
        {
            return null;
        }

        if (!ran && latest.Attempt < MaxAttempts)
        {
            return new Next(latest.Rung, latest.Attempt + 1);
        }

        // Step 0 asked for nothing: once escalated, the ladder is used up; before the ladder existed, start it.
        return new Next(latest.Rung == 0 ? (latest.Escalated ? Steps.Count + 1 : 1) : latest.Rung + 1, 1);
    }

    /// <summary>
    /// What the step came to on the device, from the agent's answer to this investigation's own request: (outcome, detail),
    /// or (null, null) for no step. Nothing from an older collection counts, so a log that did not come back is "not reported".
    /// </summary>
    /// <remarks>
    /// "deferred" wins over everything, because a step with any part held back (device updates on battery) has not had its
    /// chance yet. Then "done", "failed" and "skipped", which all ran or never can (a server, nothing offered).
    /// </remarks>
    public static (string? Outcome, string? Detail) StepResult(DeviceReportDto report, DeviceInvestigation investigation)
    {
        if (investigation.Rung == 0)
        {
            return (null, null);
        }

        if (report.Hardware is not { } hardware || hardware.CollectedUtc < investigation.OpenedUtc || hardware.Asked.Count == 0)
        {
            return ("not reported", "The device's answer to this step did not come back.");
        }

        var answers = hardware.Asked.Select(a => (Asked: a, Result: hardware.Facts.Actions?.FirstOrDefault(r => r.Action == a))).ToList();
        if (answers.FirstOrDefault(a => a.Result is null) is { Asked: { } missing })
        {
            return ("not reported", $"The agent did not report {missing}; it may be older than 0.64.0.");
        }

        foreach (var outcome in new[] { "deferred", "done", "failed", "skipped" })
        {
            if (answers.FirstOrDefault(a => a.Result!.Outcome == outcome) is { Result: { } result })
            {
                return (outcome, result.Detail);
            }
        }

        return ("not reported", "The agent's answer to this step was not one Kintsugi knows.");
    }

    /// <summary>The investigations of the ladder the newest one belongs to, newest first: back to the first gap longer than
    /// <see cref="Memory"/>, which is where <see cref="NextRung"/> starts a ladder again.</summary>
    public static IReadOnlyList<DeviceInvestigation> CurrentLadder(IEnumerable<DeviceInvestigation> history)
    {
        var ladder = new List<DeviceInvestigation>();
        foreach (var investigation in history.OrderByDescending(i => i.OpenedUtc))
        {
            if (ladder.Count > 0 && ladder[^1].OpenedUtc - investigation.OpenedUtc > Memory)
            {
                break;
            }

            ladder.Add(investigation);
        }

        return ladder;
    }

    /// <summary>The step a device on this platform actually gets: a step with nothing to ask (device updates switched off, no
    /// maker BIOS package ready for it) is passed over, not spent, and 0 when none is left or the agent has no fixes.</summary>
    public static int ForPlatform(int rung, bool windows, DeviceInvestigationSettings settings, bool makerBiosReady = false)
    {
        if (!windows)
        {
            return 0;
        }

        while (rung <= Steps.Count && (Actions(rung, settings).Count == 0 || (rung == MakerBiosRung && !makerBiosReady)))
        {
            rung++;
        }

        return rung <= Steps.Count ? rung : 0;
    }

    /// <summary>Why a person must step in, or null while the ladder still has something to try.</summary>
    /// <param name="ladder">The ladder's investigations (<see cref="CurrentLadder"/>), read only when it is used up, to say
    /// what each step came to. A step is named as done only if the device said it did it.</param>
    public static string? EscalationReason(
        DeviceReportDto report, int rung, string platform, DeviceInvestigationSettings settings, IReadOnlyList<DeviceInvestigation>? ladder = null)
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

        var steps = Steps.Select(s => (s.Name, Last: (ladder ?? []).Where(i => i.Rung == s.Rung && i.ReportedUtc is not null).MaxBy(i => i.OpenedUtc), On: Actions(s.Rung, settings).Count > 0))
            .Where(s => s.Last is not null || s.On)
            .Select(s => $"{s.Name.ToLowerInvariant()} ({Describe(s.Last, s.On)})")
            .ToList();
        return steps.Count == 0
            ? "Every automatic repair is switched off in Settings > Device Investigation, so a person needs to look at it."
            : $"It is still crashing after every repair step Kintsugi has: {string.Join("; ", steps)}. It needs repair or replacement.";
    }

    private static string Describe(DeviceInvestigation? last, bool on) => last switch
    {
        null => on ? "not reached" : "switched off",
        { StepOutcome: null } => "tried",
        { StepOutcome: "done" } => "done",
        { StepRan: true } => $"{last.StepOutcome}{Because(last.StepDetail)}",
        _ => $"could not run{Because(last.StepDetail)}",
    };

    private static string Because(string? detail) => string.IsNullOrWhiteSpace(detail) ? "" : $": {(detail.Length <= 150 ? detail : detail[..149] + "…")}";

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
}
