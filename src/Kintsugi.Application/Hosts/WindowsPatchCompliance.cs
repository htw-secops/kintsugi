using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Hosts;

/// <summary>
/// Whether a Windows host has the monthly cumulative updates it should, judged from the build and update
/// revision the agent already sends (<c>Host.OperatingSystemVersionId</c>, <c>"26200.9457"</c>) against a
/// <see cref="WindowsPatchBaseline"/>. One rule, here, so the Hosts list and anything later cannot disagree.
/// </summary>
/// <remarks>
/// Only the build that is <b>running</b> counts: an update that is installed but waiting for a restart does not make a host
/// patched, so a host below the minimum with a restart pending is <see cref="RebootRequired"/>, never
/// <see cref="Compliant"/>. Returns no verdict (null) only for a host that is not Windows. A Windows host that cannot be
/// judged is <see cref="Unknown"/> with the reason (no revision reported, no baseline row for its build, a baseline that
/// is no longer current), because "unknown" must not read as "compliant" and must not read as nothing either. A host not
/// heard from for <see cref="StaleDays"/> is <see cref="Stale"/> next, because its last report says nothing about today.
/// <para>
/// A host below the minimum whose last update scan found 0 updates is <see cref="DetectionMismatch"/>: the baseline says an
/// update is due and Windows says there is nothing to install, so something hides it (a WSUS server, a deferral, a pause, a
/// broken scan). Only a scan made on or after the baseline's release and within <see cref="StaleDays"/> counts: the server
/// keeps the last good scan, and a 0 from before the update existed (nothing was due then) or from weeks ago says nothing
/// about it. It sits after the restart check, because a host that installed the update and waits to restart also finds
/// nothing, and it counts against health exactly when the verdict it replaces would have.
/// </para>
/// <para>
/// A Windows client build older than every baseline row (Windows 10 19045, 23H2 22631) is <see cref="UnsupportedOs"/>:
/// Microsoft no longer services it, so it is behind however recent its revision. Windows 10 Extended Security Updates cannot be
/// seen from here, so a 19045 host on ESU reads unsupported too. Windows 11 24H2 (26100) is serviced for Home and Pro only until
/// <see cref="Windows11_24H2HomeProEndUtc"/>, and the edition is read from the OS name the agent sends. Windows Server is left
/// out of the older-than-every-row rule, because its builds are older than the client ones and still serviced.
/// </para>
/// <para>
/// A baseline only vouches for a host while it is current (<see cref="BaselineCurrentDays"/> after Microsoft's
/// release): after that a host at or above the old minimum is <see cref="Unknown"/> rather than <see cref="Compliant"/>,
/// since a newer update may exist that the table does not know about. A host below the old minimum is behind either
/// way, so it keeps its due/non-compliant verdict. The table is only changed by a migration (see src/CLAUDE.md).
/// </para>
/// <para>
/// <see cref="PatchVerdict.CountsAgainstHealth"/> is what the Hosts list's health colour reads, so this change did not move
/// any host between colours: the states that were Pending before still are, and a restart-pending host is only held against
/// once it is past its grace, like a non-compliant one. The 26100 Home/Pro rule counts, as the older-build rule does: a
/// host that is no longer serviced is behind, and an amber host that turned green on a date would hide it.
/// </para>
/// </remarks>
public static class WindowsPatchCompliance
{
    public const string Compliant = "COMPLIANT";
    public const string DetectionMismatch = "DETECTION_MISMATCH";
    public const string Due = "DUE";
    public const string NonCompliant = "NON_COMPLIANT";
    public const string RebootRequired = "REBOOT_REQUIRED";
    public const string Stale = "STALE";
    public const string UnsupportedOs = "UNSUPPORTED_OS";
    public const string Unknown = "UNKNOWN";

    public const int StaleDays = 7;

    /// <summary>How long after Microsoft's release a baseline still counts as the latest. Patch Tuesdays are 28 to 35 days
    /// apart, plus a week for the next one to be entered by a migration.</summary>
    public const int BaselineCurrentDays = 42;

    /// <summary>When Windows 11 24H2 (build 26100) stopped being serviced for the Home and Pro editions, which get 24
    /// months. Enterprise and Education are serviced for 36 and stay supported.</summary>
    public static readonly DateTimeOffset Windows11_24H2HomeProEndUtc = new(2026, 10, 13, 0, 0, 0, TimeSpan.Zero);

    /// <param name="updatesFound">How many updates the agent's last search found (<c>Host.WuScanUpdatesFound</c>); null when it
    /// has not reported one. Zero on a host below the baseline is <see cref="DetectionMismatch"/>.</param>
    /// <param name="scanAtUtc">When that scan ran (<c>Host.WuScanAtUtc</c>). A scan older than the baseline's release, or than
    /// <see cref="StaleDays"/>, in the future or of unknown time, is not used for <see cref="DetectionMismatch"/>.</param>
    /// <param name="restartRequired">Whether the host says it is waiting for a restart (<c>Host.RestartRequiredSinceUtc</c>).</param>
    public static PatchVerdict? Of(
        string? operatingSystem,
        string? operatingSystemVersionId,
        DateTimeOffset? lastSeenUtc,
        IReadOnlyList<WindowsPatchBaseline> baselines,
        DateTimeOffset now,
        bool restartRequired = false,
        int? updatesFound = null,
        DateTimeOffset? scanAtUtc = null)
    {
        if (PlatformBucket.From(operatingSystem) != PlatformBucket.Windows)
        {
            return null;
        }

        // Before the stale check: a host that sends no revision is unjudged, not "stale".
        if (!TryParse(operatingSystemVersionId, out var build, out var ubr))
        {
            return new PatchVerdict(Unknown, "No Windows build revision reported");
        }

        if (lastSeenUtc is null || now - lastSeenUtc.Value >= TimeSpan.FromDays(StaleDays))
        {
            return new PatchVerdict(Stale, $"No check-in for {StaleDays} days or more");
        }

        var reached = $"{build}.{ubr}";
        if (build == "26100" && now >= Windows11_24H2HomeProEndUtc && IsHomeOrPro(operatingSystem!))
        {
            return new PatchVerdict(UnsupportedOs, $"Windows 11 24H2 Home and Pro is no longer serviced ({reached})", CountsAgainstHealth: true);
        }

        var baseline = baselines.FirstOrDefault(b => b.Build == build);
        if (baseline is null)
        {
            return IsNoLongerServiced(operatingSystem, operatingSystemVersionId, baselines)
                ? new PatchVerdict(UnsupportedOs, $"Windows {reached} is a build that is no longer serviced", CountsAgainstHealth: true)
                : new PatchVerdict(Unknown, $"No patch baseline for Windows build {build}");
        }

        if (ubr >= baseline.MinUbr)
        {
            return now < baseline.EffectiveFromUtc.AddDays(BaselineCurrentDays)
                ? new PatchVerdict(Compliant, $"Windows {reached} is at or above {build}.{baseline.MinUbr}")
                : new PatchVerdict(Unknown, $"The patch baseline for build {build} is out of date, so {reached} cannot be judged");
        }

        var behind = $"Windows {reached} is behind {build}.{baseline.MinUbr}";
        var pastGrace = now >= baseline.EffectiveFromUtc.AddDays(baseline.GraceDays);
        if (restartRequired)
        {
            return new PatchVerdict(RebootRequired, $"{behind}, and a restart is pending", CountsAgainstHealth: pastGrace);
        }

        // After the restart check: a host that installed the update and waits to restart also finds nothing to install.
        if (updatesFound == 0 && scanAtUtc is { } scanAt && scanAt >= baseline.EffectiveFromUtc &&
            scanAt <= now && now - scanAt < TimeSpan.FromDays(StaleDays))
        {
            return new PatchVerdict(DetectionMismatch, $"{behind}, but the last update scan found 0 updates", CountsAgainstHealth: pastGrace);
        }

        return pastGrace
            ? new PatchVerdict(NonCompliant, behind, CountsAgainstHealth: true)
            : new PatchVerdict(Due, behind);
    }

    /// <summary>
    /// When Microsoft released the monthly update this Windows host is missing: the <see cref="WindowsPatchBaseline.EffectiveFromUtc"/>
    /// of its running build's baseline row, when its revision is below that row's <see cref="WindowsPatchBaseline.MinUbr"/>.
    /// Null for a host that is not Windows, reports no revision, has no baseline row for its build, or is at or above the
    /// minimum. The same parse and the same row as <see cref="Of"/> and <see cref="Behind"/>, with no check-in or restart test,
    /// so the restart policy's "out of date a week or more" and Patch Health cannot disagree about which hosts are behind.
    /// </summary>
    public static DateTimeOffset? BehindSince(string? operatingSystem, string? operatingSystemVersionId, IReadOnlyList<WindowsPatchBaseline> baselines) =>
        BelowBaseline(operatingSystem, operatingSystemVersionId, baselines)?.Row.EffectiveFromUtc;

    /// <summary>
    /// The sentence "Windows 26200.9457 is behind 26200.9974" for a Windows host whose running build is below its baseline's minimum,
    /// otherwise null. Judged without the stale check or the baseline's age, so a PC that has been off for weeks still says it is
    /// behind: the Autonomy page's "behind and switched off" (IP-1333). <see cref="Of"/> says the same of a PC that has checked in.
    /// </summary>
    public static string? Behind(string? operatingSystem, string? operatingSystemVersionId, IReadOnlyList<WindowsPatchBaseline> baselines) =>
        BelowBaseline(operatingSystem, operatingSystemVersionId, baselines) is { } below
            ? $"Windows {below.Build}.{below.Ubr} is behind {below.Build}.{below.Row.MinUbr}"
            : null;

    public static bool IsBelowBaseline(string? operatingSystem, string? operatingSystemVersionId, IReadOnlyList<WindowsPatchBaseline> baselines) =>
        BelowBaseline(operatingSystem, operatingSystemVersionId, baselines) is not null;

    /// <summary>The one parse and row lookup <see cref="BehindSince"/> and <see cref="Behind"/> share.</summary>
    private static (string Build, int Ubr, WindowsPatchBaseline Row)? BelowBaseline(
        string? operatingSystem, string? operatingSystemVersionId, IReadOnlyList<WindowsPatchBaseline> baselines)
    {
        if (PlatformBucket.From(operatingSystem) != PlatformBucket.Windows || !TryParse(operatingSystemVersionId, out var build, out var ubr))
        {
            return null;
        }

        var baseline = baselines.FirstOrDefault(b => b.Build == build);
        return baseline is not null && ubr < baseline.MinUbr ? (build, ubr, baseline) : null;
    }

    /// <summary>
    /// Whether this is a Windows <em>client</em> build older than every baseline row — one Microsoft no longer services,
    /// and no update will bring up to date. Windows Server is exempt: its builds are older and still serviced. Judged
    /// without the stale check, since an old build stays old however long ago it last checked in. The asset register's
    /// <c>old_build</c> (<c>IntegrationHostHealth</c>) reads this.
    /// </summary>
    public static bool IsNoLongerServiced(string? operatingSystem, string? operatingSystemVersionId, IReadOnlyList<WindowsPatchBaseline> baselines)
    {
        if (PlatformBucket.From(operatingSystem) != PlatformBucket.Windows
            || !TryParse(operatingSystemVersionId, out var build, out _)
            || baselines.Any(b => b.Build == build))
        {
            return false;
        }

        var oldest = baselines.Select(b => int.TryParse(b.Build, out var n) ? n : int.MaxValue).DefaultIfEmpty(0).Min();
        return int.TryParse(build, out var number) && number < oldest && !operatingSystem!.Contains("Server", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Home or Pro as a word of the OS name ("Windows 11 Pro 24H2 (26100)"), so Enterprise and Education, which
    /// are serviced longer, do not match.</summary>
    private static bool IsHomeOrPro(string operatingSystem) =>
        System.Text.RegularExpressions.Regex.IsMatch(operatingSystem, @"\b(Home|Pro)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Reads <c>"26200.9457"</c> (or <c>"10.0.26200.9457"</c>); anything else is not a verdict.</summary>
    private static bool TryParse(string? versionId, out string build, out int ubr)
    {
        build = string.Empty;
        ubr = 0;
        var text = versionId?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (text.StartsWith("10.0.", StringComparison.Ordinal))
        {
            text = text[5..];
        }

        var parts = text.Split('.');
        if (parts.Length != 2 || parts[0].Length == 0 || !parts[0].All(char.IsAsciiDigit) || !int.TryParse(parts[1], out ubr) || ubr < 0)
        {
            return false;
        }

        build = parts[0];
        return true;
    }
}

/// <summary>One verdict: the state word, the reason an administrator reads, and whether the Hosts list's health colour holds it
/// against the host (<see cref="HostStanding"/>).</summary>
public readonly record struct PatchVerdict(string State, string Reason, bool CountsAgainstHealth = false);
