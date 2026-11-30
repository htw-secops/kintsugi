using System.Text.RegularExpressions;
using Kintsugi.Application.LogCollections;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.DeviceReport;

public record HealthEventFact(DateTimeOffset OccurredUtc, HostEventKind Kind, string Source, string? Detail);

public record KintsugiActionFact(DateTimeOffset AtUtc, string Kind, string Subject);

/// <summary>
/// Reads what one device logged and what Kintsugi did to it, and lists what the problem could be, with the
/// evidence for each and what to check next.
/// </summary>
/// <remarks>
/// <b>A hint, never a verdict.</b> The rules are fixed and every hypothesis carries the evidence it came from. Some
/// evidence (a disk retrying reads) is only in the log, so it appears once a log has been collected. Kintsugi does
/// not read battery or power state on Windows and Linux, and says so rather than ruling it out.
/// </remarks>
public static class DeviceReportAnalyzer
{
    /// <summary>Kintsugi counts as possibly involved only if it installed something in the 30 minutes before.</summary>
    public static readonly TimeSpan InvolvementWindow = TimeSpan.FromMinutes(30);

    private static readonly Regex StorageLine = new(@"\b(disk|nvme|smart|i/o error|ata\d|blk_update_request|scsi|ntfs|filesystem|file system)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StorageEvent = new("s\\.m\\.a\\.r\\.t|nvme|\\bssd\\b|\\bdisk\\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static DeviceReportNearbyDto? NearestBefore(DateTimeOffset at, IReadOnlyList<KintsugiActionFact> actions)
    {
        var nearest = actions.Where(a => a.AtUtc <= at).OrderByDescending(a => a.AtUtc).FirstOrDefault();
        if (nearest is null)
        {
            return null;
        }

        var before = at - nearest.AtUtc;
        return new DeviceReportNearbyDto(nearest.Kind, nearest.Subject, nearest.AtUtc, Math.Round(before.TotalMinutes, 1), before <= InvolvementWindow);
    }

    /// <param name="hardware">The last hardware check of a Windows device (an automatic investigation), or null. When present
    /// it replaces guesses with facts: what the fatal-error records actually name, whether each shutdown was on battery, the
    /// disks' own health, the memory test, the BIOS against the maker's newest, and what Kintsugi has already done.</param>
    public static IReadOnlyList<DeviceHypothesisDto> Analyze(
        string platform,
        IReadOnlyList<HealthEventFact> health,
        IReadOnlyList<KintsugiActionFact> actions,
        IReadOnlyList<LogEntryDto>? log,
        DeviceReportHardwareDto? hardware = null)
    {
        var result = AnalyzeEvents(platform, health, actions, log, hardware);
        if (hardware is not null)
        {
            result.AddRange(HardwareHypotheses(hardware, health.Any(e => e.Kind == HostEventKind.UnexpectedShutdown)));
        }

        return result
            .OrderBy(r => r.rank).ThenByDescending(r => r.evidence)
            .Select(r => r.h)
            .ToList();
    }

    private static List<(int rank, int evidence, DeviceHypothesisDto h)> AnalyzeEvents(
        string platform,
        IReadOnlyList<HealthEventFact> health,
        IReadOnlyList<KintsugiActionFact> actions,
        IReadOnlyList<LogEntryDto>? log,
        DeviceReportHardwareDto? hardware)
    {
        var facts = hardware?.Facts;
        var sections = (facts?.FatalErrors ?? []).SelectMany(e => e.Sections ?? []).ToList();
        var shutdowns = health.Where(e => e.Kind == HostEventKind.UnexpectedShutdown).ToList();
        var fatal = health.Where(e => e.Kind == HostEventKind.HardwareErrorFatal).ToList();
        var corrected = health.Where(e => e.Kind == HostEventKind.HardwareErrorCorrected).ToList();

        var storageEvents = health.Where(e => e.Kind != HostEventKind.UnexpectedShutdown && StorageEvent.IsMatch($"{e.Source} {e.Detail}")).ToList();
        var memoryOrCpuFatal = fatal.Except(storageEvents).ToList();
        var memoryOrCpuCorrected = corrected.Except(storageEvents).ToList();
        var batteryEvents = health.Where(e => e.Source.Contains("battery", StringComparison.OrdinalIgnoreCase)).ToList();
        var storageLog = (log ?? []).Where(e => e.Sev is "Error" or "Warning" or "Critical" && StorageLine.IsMatch($"{e.Src} {e.Msg}")).ToList();
        var powerShutdowns = shutdowns.Where(e => Regex.IsMatch(e.Detail ?? "", "power (was lost|button)", RegexOptions.IgnoreCase)).ToList();
        var panics = shutdowns.Where(e => e.Source.Contains("panic", StringComparison.OrdinalIgnoreCase)).ToList();

        var result = new List<(int rank, int evidence, DeviceHypothesisDto h)>();

        // Decoded records say what failed, which a guess from the message text cannot: those are hypotheses of their own
        // (HardwareHypotheses), and this generic one is only for a device whose records were not decoded.
        if (sections.Count == 0
            && (memoryOrCpuFatal.Count > 0 || memoryOrCpuCorrected.Count >= 3 || (memoryOrCpuCorrected.Count > 0 && memoryOrCpuFatal.Count == 0 && shutdowns.Count > 0)))
        {
            var evidence = new List<string>();
            if (memoryOrCpuFatal.Count > 0)
            {
                evidence.Add($"{memoryOrCpuFatal.Count} fatal hardware error{S(memoryOrCpuFatal.Count)} in 30 days ({Sources(memoryOrCpuFatal)}).");
                if (shutdowns.Count > 0)
                {
                    evidence.Add("A fatal hardware error is the processor or memory reporting it cannot continue, which looks like a sudden shutdown, not a software crash.");
                }
            }

            if (memoryOrCpuCorrected.Count > 0)
            {
                evidence.Add($"{memoryOrCpuCorrected.Count} corrected hardware error{S(memoryOrCpuCorrected.Count)} as well, which often come before the fatal ones.");
            }

            var confidence = memoryOrCpuFatal.Count > 0 ? "High" : memoryOrCpuCorrected.Count >= 3 ? "Medium" : "Low";
            result.Add((Rank(confidence), evidence.Count, new DeviceHypothesisDto("Hardware fault in the processor or memory", confidence, evidence, MemoryNext(platform, hardware))));
        }

        if (storageEvents.Count > 0 || storageLog.Count >= 2)
        {
            var evidence = new List<string>();
            foreach (var e in storageEvents.Take(3))
            {
                evidence.Add(e.Detail ?? e.Source);
            }

            if (storageLog.Count >= 2)
            {
                evidence.Add($"{storageLog.Count} storage warnings or errors in the collected log (for example: {Trim(storageLog.OrderByDescending(e => e.T).First().Msg, 110)}).");
            }

            var confidence = storageEvents.Any(e => e.Kind == HostEventKind.HardwareErrorFatal) ? "High" : storageLog.Count >= 5 || storageEvents.Count > 0 ? "Medium" : "Low";
            result.Add((Rank(confidence), evidence.Count, new DeviceHypothesisDto("A failing disk or SSD", confidence, evidence,
                ["Back up the device before any other step.", platform == "macOS" ? "Book a repair at an authorised service provider: the SSD is part of the board on current Macs." : "Check the disk's health in the maker's tool or with SMART, and replace it if it reports problems."])));
        }

        // A hardware check read the power source at each shutdown and the battery's wear off the device, so the battery is
        // judged from those (HardwareHypotheses) rather than guessed at here, and nobody is asked.
        var powerFromDevice = facts?.Shutdowns is { Count: > 0 } || facts?.Battery is not null;
        if (!powerFromDevice && (batteryEvents.Count > 0 || powerShutdowns.Count >= 2))
        {
            var evidence = new List<string>();
            if (batteryEvents.Count > 0)
            {
                evidence.Add(batteryEvents[0].Detail ?? "The battery reports it needs service.");
            }

            if (powerShutdowns.Count > 0)
            {
                evidence.Add($"{powerShutdowns.Count} shutdown{S(powerShutdowns.Count)} blamed on power being lost or the power button held down.");
            }

            var batteryConfidence = batteryEvents.Count > 0 ? "Medium" : "Low";
            result.Add((Rank(batteryConfidence), evidence.Count, new DeviceHypothesisDto("The battery or the power supply", batteryConfidence, evidence,
                ["Replace the battery at the next service.", "Ask whether it shut down on battery or on the charger."])));
        }
        else if (!powerFromDevice && shutdowns.Count > 0 && platform is "Windows" or "Linux")
        {
            result.Add((Rank("Low"), 0, new DeviceHypothesisDto("The battery or the power supply", "Low",
                [$"Kintsugi does not read battery or power state on {platform}, so there is nothing here to confirm or rule it out."],
                ["Ask whether it shut down on battery or on the charger, and check the power supply."])));
        }

        if (shutdowns.Count > 0 && fatal.Count == 0 && storageEvents.Count == 0)
        {
            var evidence = new List<string> { $"{shutdowns.Count} unexpected shutdown{S(shutdowns.Count)} with no hardware error logged." };
            if (panics.Count > 0)
            {
                evidence.Add($"{panics.Count} kernel panic record{S(panics.Count)} saved, which points at the operating system or a driver.");
            }

            result.Add((Rank(panics.Count > 0 ? "Medium" : "Low"), evidence.Count, new DeviceHypothesisDto("A software or driver crash", panics.Count > 0 ? "Medium" : "Low", evidence,
                ["Update the firmware, drivers and operating system.", log is null ? "Collect the log to read what ran before each shutdown." : "Read the log lines around each shutdown."])));
        }

        var involved = shutdowns.Select(s => (s, near: NearestBefore(s.OccurredUtc, actions))).Where(x => x.near is { Within30Minutes: true }).ToList();
        if (shutdowns.Count > 0)
        {
            var evidence = new List<string>();
            foreach (var (s, near) in involved.Take(3))
            {
                evidence.Add($"{near!.Subject} was installed {Minutes(near.MinutesBefore)} before the shutdown on {s.OccurredUtc:d MMM HH:mm} UTC.");
            }

            evidence.Add(involved.Count == 0
                ? $"None of the {shutdowns.Count} shutdown{S(shutdowns.Count)} came within 30 minutes of an install by Kintsugi."
                : $"{involved.Count} of {shutdowns.Count} shutdown{S(shutdowns.Count)} came within 30 minutes of an install; the others did not.");
            var confidence = involved.Count == 0 ? "Unlikely" : involved.Count * 3 > shutdowns.Count ? "Medium" : "Low";
            result.Add((Rank(confidence), involved.Count, new DeviceHypothesisDto("Kintsugi patching", confidence, evidence,
                involved.Count == 0 ? ["Nothing to do on the patching side."] : ["Check whether the installer left the device busy, and whether a restart was asked for."])));
        }

        return result;
    }

    /// <summary>What the hardware check found, as hypotheses with their evidence, and the steps Kintsugi took instead of
    /// listing them for a person.</summary>
    private static IEnumerable<(int rank, int evidence, DeviceHypothesisDto h)> HardwareHypotheses(DeviceReportHardwareDto hardware, bool anyShutdown)
    {
        var facts = hardware.Facts;
        var records = facts.FatalErrors ?? [];
        var sections = records.SelectMany(e => e.Sections ?? []).ToList();
        var memoryTest = MemoryTestLine(hardware);
        var bios = BiosLine(hardware);

        if (records.Count > 0 && sections.Count > 0 && sections.All(s => s.Kind == "firmware-crashlog"))
        {
            var boot = records.Count(e => e.Notify == "BOOT");
            var evidence = new List<string>
            {
                $"{records.Count} fatal hardware record{S(records.Count)} decoded: {(boot == records.Count ? "each was found at start-up (BOOT)" : $"{boot} found at start-up")}, and every section is a reference to the processor firmware's own crash log (Intel CrashLog), not a memory, processor or PCIe error report.",
                "That is the firmware recording that the session before ended in a hang or a hard power-off. It does not name a failing part.",
            };
            evidence.AddRange(new[] { bios, memoryTest }.OfType<string>());
            yield return (Rank("Medium"), evidence.Count, new DeviceHypothesisDto("The device hung or lost power, and the firmware logged a crash", "Medium", evidence,
            [
                hardware.Bios.Verdict == "Behind" ? "Get the BIOS to the maker's newest first: hangs like this are what BIOS updates fix." : "Update the chipset, graphics and Intel management engine drivers.",
                "If it keeps happening on the newest BIOS, give the maker these dates: the crash log is theirs to read.",
            ]));
        }

        foreach (var kind in new[] { "memory", "processor", "pcie" })
        {
            var matching = sections.Where(s => s.Kind == kind).ToList();
            if (matching.Count == 0)
            {
                continue;
            }

            var named = matching.Select(s => string.Join(", ", new[] { s.Fru, s.Detail }.Where(t => !string.IsNullOrWhiteSpace(t)))).Where(t => t.Length > 0).Distinct().Take(3).ToList();
            var evidence = new List<string> { $"{matching.Count} decoded fatal error section{S(matching.Count)} name{(matching.Count == 1 ? "s" : "")} the {Part(kind)}{(named.Count > 0 ? $": {string.Join("; ", named)}" : ".")}" };
            var confidence = "High";
            if (kind == "memory" && facts.MemoryTest?.Passed == true)
            {
                confidence = "Medium";
            }

            evidence.AddRange(new[] { kind == "memory" ? memoryTest : null, bios }.OfType<string>());
            yield return (Rank(confidence), evidence.Count, new DeviceHypothesisDto($"A {Part(kind)} fault", confidence, evidence, kind switch
            {
                "memory" => ["Replace the memory module named above, or the board where memory is soldered.", "Back up the device first."],
                "pcie" => ["Update the driver and firmware of the device named above.", "If it continues, have the maker replace it."],
                _ => ["Update the BIOS and chipset drivers.", "If it continues on the newest BIOS, have the maker replace the board."],
            }));
        }

        if (facts.MemoryTest is { Passed: false } failed && !sections.Any(s => s.Kind == "memory"))
        {
            yield return (Rank("High"), 1, new DeviceHypothesisDto("A memory fault", "High",
                [$"Windows Memory Diagnostic found errors{(failed.LastRunUtc is { } at ? $" on {at:d MMM}" : "")}."],
                ["Replace the memory, or the board where memory is soldered.", "Back up the device first."]));
        }

        var badDisks = (facts.Disks ?? [])
            .Where(d => (d.Health is { } h && !h.Equals("Healthy", StringComparison.OrdinalIgnoreCase)) || d.ReadErrorsUncorrected > 0 || d.WriteErrorsUncorrected > 0 || d.WearPercent >= 90)
            .ToList();
        if (badDisks.Count > 0)
        {
            var failing = badDisks.Any(d => d.Health is { } h && !h.Equals("Healthy", StringComparison.OrdinalIgnoreCase) || d.ReadErrorsUncorrected > 0);
            var evidence = badDisks.Select(d => $"{d.Name ?? "A disk"}: health {d.Health ?? "unknown"}"
                + (d.WearPercent is { } w ? $", {w:0}% worn" : "")
                + (d.ReadErrorsUncorrected is > 0 ? $", {d.ReadErrorsUncorrected} uncorrected read errors" : "")
                + (d.WriteErrorsUncorrected is > 0 ? $", {d.WriteErrorsUncorrected} uncorrected write errors" : "") + ".").ToList();
            var confidence = failing ? "High" : "Medium";
            yield return (Rank(confidence), evidence.Count, new DeviceHypothesisDto("The disk is failing or worn out", confidence, evidence,
                ["Back up the device before any other step.", "Replace the disk."]));
        }

        var shutdowns = facts.Shutdowns ?? [];
        var known = shutdowns.Where(s => s.OnAc is not null).ToList();
        var onBattery = known.Where(s => s.OnAc == false).ToList();
        var wear = facts.Battery?.WearPercent;
        if (known.Count > 0 || wear is not null)
        {
            var evidence = new List<string>();
            if (known.Count > 0)
            {
                var lowest = onBattery.Where(s => s.ChargePercent is not null).Select(s => s.ChargePercent!.Value).DefaultIfEmpty(-1).Min();
                evidence.Add(onBattery.Count == 0
                    ? $"All {known.Count} shutdown{S(known.Count)} whose power source Windows recorded happened on the charger, which rules out a flat battery."
                    : $"{onBattery.Count} of {known.Count} shutdown{S(known.Count)} happened on battery{(lowest >= 0 ? $" (lowest charge {lowest:0}%)" : "")}.");
            }

            if (wear is { } w)
            {
                evidence.Add($"The battery holds {w}% less than when new{(facts.Battery?.CycleCount is { } c ? $", after {c} charge cycles" : "")}.");
            }

            var ranFlat = onBattery.Any(s => s.ChargePercent is <= 10);
            var confidence = ranFlat ? "High"
                : onBattery.Count > 0 && wear >= 40 ? "Medium"
                : known.Count > 0 && onBattery.Count == 0 && (wear ?? 0) < 40 ? "Unlikely"
                : onBattery.Count > 0 || wear >= 40 ? "Low"
                : "Unlikely";
            if (anyShutdown || wear >= 40)
            {
                yield return (Rank(confidence), evidence.Count, new DeviceHypothesisDto("The battery or the power supply", confidence, evidence,
                    wear >= 40 || ranFlat ? ["Replace the battery."]
                    : onBattery.Count > 0 ? ["Check the battery in the maker's diagnostics."]
                    : ["Nothing to do on the battery: check the charger and the wall socket only if it keeps happening."]));
            }
        }

        // With decoded records the BIOS line is already part of their hypothesis.
        if (hardware.Bios.Verdict == "Behind" && sections.Count == 0)
        {
            yield return (Rank("Low"), 1, new DeviceHypothesisDto("The BIOS is out of date", "Low", [bios!],
                [OfferedFirmware(facts) ? "Kintsugi is installing it from Windows Update; it takes effect at the next restart." : "Windows Update does not offer it yet: install it from the maker's support site."]));
        }
    }

    private static string Part(string kind) => kind switch { "memory" => "memory", "pcie" => "PCIe device", _ => "processor" };

    private static bool OfferedFirmware(HardwareFacts facts) =>
        (facts.DeviceUpdates?.Offered ?? []).Any(o => string.Equals(o.DriverClass, "Firmware", StringComparison.OrdinalIgnoreCase));

    private static string? BiosLine(DeviceReportHardwareDto hardware)
    {
        var bios = hardware.Bios;
        var released = bios.LatestReleased is { } d ? $", released {d:d MMM yyyy}" : "";
        return bios.Verdict switch
        {
            "Current" => $"The BIOS ({bios.Installed}) is the newest {bios.Source} publishes ({bios.Latest}{released}).",
            "Behind" => $"The BIOS is {bios.Installed}; {bios.Source} publishes {bios.Latest}{released}.",
            _ => bios.Installed is null ? null : $"The BIOS is {bios.Installed}; whether that is the maker's newest could not be checked.",
        };
    }

    private static string? MemoryTestLine(DeviceReportHardwareDto hardware)
    {
        var test = hardware.Facts.MemoryTest;
        return test?.Passed switch
        {
            true => $"Windows Memory Diagnostic passed{(test.LastRunUtc is { } at ? $" on {at:d MMM}" : "")}.",
            false => $"Windows Memory Diagnostic found errors{(test.LastRunUtc is { } at ? $" on {at:d MMM}" : "")}.",
            _ => test?.ScheduledUtc is not null ? "Kintsugi scheduled Windows Memory Diagnostic for the next restart." : null,
        };
    }

    private static int Rank(string confidence) => confidence switch { "High" => 0, "Medium" => 1, "Low" => 2, _ => 3 };

    private static string S(int n) => n == 1 ? "" : "s";

    private static string Minutes(double m) => m < 60 ? $"{Math.Round(m)} min" : $"{(int)(m / 60)} h {Math.Round(m % 60):00} min";

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static string Sources(IEnumerable<HealthEventFact> events) => string.Join(", ", events.Select(e => e.Source).Distinct().Take(3));

    private static IReadOnlyList<string> MemoryNext(string platform, DeviceReportHardwareDto? hardware) => platform switch
    {
        // With a hardware check, the memory test and the updates are Kintsugi's to run; what is left for a person is the repair.
        "Windows" when hardware is not null => ["If the memory test fails or the errors continue on the newest BIOS, replace the device: it will keep losing work until then."],
        "Windows" => ["Run the maker's diagnostics and a memory test.", "Update the BIOS and chipset drivers.", "If a test fails, replace the device: it will keep losing work until then."],
        "macOS" => ["Run Apple Diagnostics (hold D while starting up).", "Book a repair if it reports a fault."],
        _ => ["Replace or reseat the memory module named in the log.", "Run a memory test in a maintenance window.", "Check the server's management controller (iDRAC, iLO) hardware log."],
    };
}
