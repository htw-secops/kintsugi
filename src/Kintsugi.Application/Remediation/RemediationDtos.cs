namespace Kintsugi.Application.Remediation;

/// <param name="Key">Stable across days ("app:google chrome"), so a started task is still started tomorrow.</param>
/// <param name="Group">"now", "next", "later", "blocked" or "done": the column of the board it sits in.</param>
/// <param name="Kind">"kev", "cve", "patching", "script" or "mapping": what kind of problem it is.</param>
/// <param name="Why">One line on what is wrong, in the words an administrator uses.</param>
/// <param name="Affects">What it touches, for example "14 devices".</param>
/// <param name="Fix">What starts the work, for example "Patch now". The web turns <paramref name="FixKind"/> into a screen.</param>
/// <param name="Target">The application the task is about, so the web can open that one; null when the task is about many things.</param>
/// <param name="Status">"open", "waiting", "inProgress", "done" or "blocked". Waiting: a signed fix exists, devices have not updated.</param>
/// <param name="Needs">"person" (somebody has to act), "automatic" (Kintsugi is waiting on devices; nothing to do) or "done".</param>
/// <param name="ClosedByCheck">The 3-hour check found the problem gone and closed the task.</param>
/// <param name="Reopened">Marked done on an earlier day, and the problem is still there.</param>
public record RemediationTaskDto(
    string Key,
    string Group,
    string Kind,
    string Title,
    string Why,
    string Affects,
    string Fix,
    string FixKind,
    string Status,
    string? Owner,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? DoneUtc,
    bool Reopened,
    string? Target = null,
    string Needs = "person",
    bool ClosedByCheck = false);

/// <param name="DevicesValidUntilUtc">Null when there is no verified KEV device count. Other tasks remain available.</param>
/// <param name="LastCheckedUtc">When the last check ran; null before the first one.</param>
/// <param name="NextCheckUtc">When the next scheduled check is due.</param>
public record RemediationDto(
    IReadOnlyList<RemediationTaskDto> Tasks,
    DateTimeOffset? DevicesValidUntilUtc,
    DateTimeOffset? LastCheckedUtc = null,
    DateTimeOffset? NextCheckUtc = null);
