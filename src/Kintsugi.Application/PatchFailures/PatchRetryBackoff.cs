using System.Text.RegularExpressions;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.PatchFailures;

/// <summary>
/// When a row that keeps failing is left off an agent's work list, so a broken script or a stale package
/// is tried once a day and not every cycle.
/// </summary>
/// <remarks>
/// <para>
/// Before this nothing limited a retry: <see cref="PatchFailure.RecordAnotherFailure"/> only counts, so
/// a row failed every cycle for as long as it was served (1,812 retries across 876 rows on 2 Dec 2026).
/// The Failed Updates screen already folds those into one row; this is what stops the attempts.
/// </para>
/// <para>
/// <strong>A backoff, not a permanent park, and that is deliberate.</strong> The cause is often outside
/// Kintsugi and clears by itself: PDF Architect 9 failed on every host because winget's manifest pinned a
/// stale installer hash, and the host needs no change once that is corrected upstream. A parked row would
/// never find out. So after <see cref="FreeAttempts"/> failures the row is still offered, once per
/// <see cref="Interval"/>.
/// </para>
/// <para>
/// Three things end the wait early, because each is a reason the next attempt could succeed: the path's
/// latest version is not the one that failed (a new target), the failure was settled (a signed repair
/// settles the path's failures as <see cref="PatchFailureResolution.ScriptRepaired"/>), and an
/// administrator's Patch now (the work-list handler checks for a live forced run).
/// </para>
/// <para>
/// The count is <see cref="PatchFailure.FailureCount"/>, every failure of the row since it opened, not
/// only identical ones. A failure that changes shape is still a failure, and counting only identical
/// ones would need a new column for a small gain.
/// </para>
/// </remarks>
public static class PatchRetryBackoff
{
    /// <summary>Failures a row gets, one per cycle, before it backs off. The median failing row had 3
    /// attempts and the worst 18, so this leaves a transient fault (a busy installer, a flaky download)
    /// room to clear without waiting.</summary>
    public const int FreeAttempts = 5;

    /// <summary>Failures before a row backs off when its output names a cause no retry can clear
    /// (<see cref="WillRepeat"/>): the second one is the proof it was not a passing fault.</summary>
    public const int FreeAttemptsWhenItWillRepeat = 2;

    // Outputs whose next attempt on the same host can only end the same way, because what stops it is on the PC and no
    // retry changes it: an uninstaller that waits for a click (PDF Architect 9: 374 runs on 28 PCs, each holding the PC
    // for 20 minutes before it was stopped), and an MSIX app winget cannot upgrade as SYSTEM (Claude, the new Teams).
    // The texts are the winget script's (WingetUpgradeScript), and ApplicationUpdateFailure explains the same ones.
    private static readonly Regex WillRepeatOutput = new(
        @"uninstaller has no silent mode|the uninstall of .+ was still running after 20 minutes and was stopped|is installed as an MSIX package",
        RegexOptions.Compiled);

    /// <summary>Whether <paramref name="details"/> names a cause the next attempt cannot clear.</summary>
    public static bool WillRepeat(string? details) => details is not null && WillRepeatOutput.IsMatch(details);

    /// <summary>How long a backed-off row waits since its last failure before it is offered again.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>
    /// Whether <paramref name="failure"/> keeps its row off the work list right now.
    /// </summary>
    /// <param name="failure">The host's outstanding failure for the application.</param>
    /// <param name="latestVersion">The path's latest version, what an attempt now would try to reach.</param>
    /// <param name="nowUtc">The time to judge against.</param>
    public static bool IsWaiting(PatchFailure failure, string? latestVersion, DateTimeOffset nowUtc) =>
        failure.Resolution == PatchFailureResolution.Outstanding
        && failure.FailureCount >= (WillRepeat(failure.Details) ? FreeAttemptsWhenItWillRepeat : FreeAttempts)
        // A different target is a different attempt. No recorded target counts as the same one.
        && (failure.AttemptedVersion is null
            || string.Equals(failure.AttemptedVersion, latestVersion, StringComparison.OrdinalIgnoreCase))
        && nowUtc - failure.LastFailedUtc < Interval;
}
