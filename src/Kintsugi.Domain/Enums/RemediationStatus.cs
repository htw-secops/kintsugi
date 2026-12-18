namespace Kintsugi.Domain.Enums;

/// <summary>
/// Where one host stands on one CVE-affected application or operating system: will Kintsugi fix it, and if not, why not.
/// Computed on read by <c>CveRemediationPlanner</c> (never stored), in the order its rules are written.
/// </summary>
/// <remarks>
/// Append-only. Goes on the wire by name (like <c>ExposureRoute</c>). Mirrored in <c>web/lib/domain/entities/cve_remediation.dart</c> (<c>RemediationStatus</c>), whose mapper reads an
/// unknown value from a newer server as <see cref="NoFixYet"/>, the louder one. The first four are "patchable"
/// (<c>CveRemediationPlanner.IsPatchable</c>): Kintsugi has a fix on its way. Every other status needs containment.
/// </remarks>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum RemediationStatus
{
    /// <summary>A forced run (Patch now) is already outstanding for this host and subject.</summary>
    PatchNowRaised,

    /// <summary>A signed update is waiting and the host will take it in its normal cycle (or on Patch now).</summary>
    PatchingOnSchedule,

    /// <summary>Linux: the distribution's own updater installs the fix unattended.</summary>
    DistributionUpdates,

    /// <summary>An update is waiting but the host has not checked in for a day.</summary>
    Offline,

    /// <summary>The host is in maintenance mode, so nothing is forced on it.</summary>
    InMaintenance,

    /// <summary>An update script exists but nobody has signed it, so no agent runs it.</summary>
    WaitingForSignature,

    /// <summary>The update's own AI-written script is failing on this host.</summary>
    ScriptFailing,

    /// <summary>Kintsugi has not researched an upgrade path for this application yet.</summary>
    NotResearched,

    /// <summary>Research found no way for Kintsugi to update it.</summary>
    NoUpgradePath,

    /// <summary>A managed-application rule says another tool patches it.</summary>
    ManagedElsewhere,

    /// <summary>A per-user install, which no agent is served an upgrade for.</summary>
    PerUserInstall,

    /// <summary>Windows Server, which is never updated unattended.</summary>
    ServerWindow,

    /// <summary>The operating-system update is stuck on a full disk.</summary>
    DiskFull,

    /// <summary>Nothing is waiting: the newest version Kintsugi knows of is already installed.</summary>
    NoFixYet,

    /// <summary>Confirmed exposure with no verified fix for this host and installed version.</summary>
    ReviewFix,
}
