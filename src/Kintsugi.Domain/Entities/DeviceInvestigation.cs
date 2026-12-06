using Kintsugi.Domain.Common;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One investigation Kintsugi ran by itself when a device turned Unstable: it asked the device for its log, wrote
/// down the likely cause and the fix, and told support. What a person used to do from the device report by hand.
/// </summary>
/// <remarks>
/// Waiting while <see cref="ReportedUtc"/> is null; reported after. The report is a hint with its evidence, like the
/// device report it is built from, and says whether the AI wrote it. Each investigation is one step of the repair
/// ladder (<see cref="Rung"/>), and only an <see cref="Escalated"/> one is sent to Slack. See "Automatic investigation"
/// and "The repair ladder" in <c>src/CLAUDE.md</c>, and <c>RunDeviceInvestigationsCommandHandler</c>.
/// </remarks>
public class DeviceInvestigation : BaseEntity
{
    /// <summary>The name on the log request and the device's timeline: nobody pressed anything.</summary>
    public const string Requester = "Kintsugi (automatic)";

    public const int MaxWhyLength = 1000;
    public const int MaxCauseLength = 300;
    public const int MaxReportLength = 8000;
    public const int MaxAlertErrorLength = 500;
    public const int MaxEscalatedBecauseLength = 1000;
    public const int MaxStepOutcomeLength = 20;
    public const int MaxStepDetailLength = 300;

    /// <summary>How many times a failed alert is sent again, one pass apart, before it is left on the page.</summary>
    public const int MaxAlertAttempts = 5;

    public Guid HostId { get; private set; }

    public DateTimeOffset OpenedUtc { get; private set; }

    /// <summary>Why the device was Unstable when this was opened, in the health assessment's words.</summary>
    public string Why { get; private set; } = default!;

    /// <summary>The repair ladder's step this investigation asked the device for (<c>DeviceRepairLadder</c>), from 1; 0 when
    /// it asked for no fix: the ladder was used up, or the device's agent has none.</summary>
    public int Rung { get; private set; }

    /// <summary>Which try at <see cref="Rung"/> this is, from 1: a step the device could not run is asked again
    /// (<c>DeviceRepairLadder.MaxAttempts</c>) rather than counted as tried.</summary>
    public int Attempt { get; private set; } = 1;

    /// <summary>What the step came to on the device, worked out at report time from the agent's own answer: "done", "failed"
    /// or "skipped" ran (or never can), "deferred" or "not reported" did not run. Null for no step, and for investigations
    /// from before this was recorded, which count as run.</summary>
    public string? StepOutcome { get; private set; }

    /// <summary>The agent's words for <see cref="StepOutcome"/>, such as why it was deferred.</summary>
    public string? StepDetail { get; private set; }

    /// <summary>Kintsugi can do nothing more and a person must: repair or replace the device. The only reports sent to Slack.</summary>
    public bool Escalated { get; private set; }

    /// <summary>Why it was escalated, in words: the failing part, or the repairs already tried.</summary>
    public string? EscalatedBecause { get; private set; }

    /// <summary>Fatal hardware errors in 30 days at opening, for the record. The ladder decides when the next one opens
    /// (<c>DeviceRepairLadder.NextRung</c>), from the errors logged after the last step had time to work.</summary>
    public int FatalErrorsAtOpen { get; private set; }

    /// <summary>The log request this investigation waits for; null when one could not be made.</summary>
    public Guid? LogCollectionId { get; private set; }

    public DateTimeOffset? ReportedUtc { get; private set; }

    public string? LikelyCause { get; private set; }

    public string? Report { get; private set; }

    public bool WrittenByAi { get; private set; }

    public DateTimeOffset? AlertedUtc { get; private set; }

    public string? AlertError { get; private set; }

    public int AlertAttempts { get; private set; }

    private DeviceInvestigation()
    {
    }

    public static DeviceInvestigation Open(
        Guid hostId, string why, int fatalErrors, Guid? logCollectionId, DateTimeOffset now, int rung = 0, int attempt = 1) => new()
    {
        HostId = hostId,
        Why = Cut(why, MaxWhyLength),
        Rung = rung,
        Attempt = Math.Max(1, attempt),
        FatalErrorsAtOpen = fatalErrors,
        LogCollectionId = logCollectionId,
        OpenedUtc = now,
    };

    /// <param name="escalatedBecause">Null while Kintsugi is still repairing it; otherwise why a person must step in.</param>
    /// <param name="stepOutcome">What the step came to on the device (<see cref="StepOutcome"/>); null when it asked for none.</param>
    public void Reported(
        string likelyCause, string report, bool writtenByAi, DateTimeOffset now, string? escalatedBecause = null,
        string? stepOutcome = null, string? stepDetail = null)
    {
        StepOutcome = stepOutcome is null ? null : Cut(stepOutcome, MaxStepOutcomeLength);
        StepDetail = stepDetail is null ? null : Cut(stepDetail, MaxStepDetailLength);
        Escalated = escalatedBecause is not null;
        EscalatedBecause = escalatedBecause is null ? null : Cut(escalatedBecause, MaxEscalatedBecauseLength);
        LikelyCause = Cut(likelyCause, MaxCauseLength);
        Report = Cut(report, MaxReportLength);
        WrittenByAi = writtenByAi;
        ReportedUtc = now;
        MarkUpdated();
    }

    public void Alerted(DateTimeOffset now)
    {
        AlertedUtc = now;
        AlertError = null;
        AlertAttempts++;
        MarkUpdated();
    }

    public void AlertFailed(string error)
    {
        AlertError = Cut(error, MaxAlertErrorLength);
        AlertAttempts++;
        MarkUpdated();
    }

    /// <summary>Escalated, reported, not yet sent, and not given up on. A step of the ladder that is still repairing tells nobody.</summary>
    public bool AlertDue => Escalated && ReportedUtc is not null && AlertedUtc is null && AlertAttempts < MaxAlertAttempts;

    /// <summary>Whether the step ran on the device, or never can there (a server, nothing to install). A step deferred (on battery)
    /// or never reported did not, and is not counted as tried.</summary>
    public bool StepRan => StepOutcome is null or "done" or "failed" or "skipped";

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
