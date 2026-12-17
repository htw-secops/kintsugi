namespace Kintsugi.Domain.Enums;

/// <summary>What happened, on the host's activity timeline.</summary>
/// <remarks>
/// Stored by name, so a value can be added but never renamed. Everything here is something the
/// *server* saw; what the person at the host did (the warning shown, a Delay click) is not on this
/// list yet because no agent reports it.
/// </remarks>
public enum HostEventKind
{
    /// <summary>An administrator pressed Patch now. <c>Actor</c> is who.</summary>
    PatchNowRequested,

    /// <summary>The host's agent collected a Patch now request.</summary>
    PatchNowPickedUp,

    /// <summary>An application was patched to a new version.</summary>
    ApplicationPatched,

    /// <summary>The operating system's pending update was installed.</summary>
    OperatingSystemPatched,

    /// <summary>An install failed. Repeats of the same failure are folded into one event with a count.</summary>
    PatchFailed,

    /// <summary>An administrator cleared a failure by hand. <c>Actor</c> is who.</summary>
    FailureDismissed,

    /// <summary>The device shut down without being asked to and without a clean shutdown: power loss, a
    /// crash, a reset. Reported by the agent from the operating system's own log, so a restart that
    /// Windows, a person or Kintsugi asked for is not one.</summary>
    UnexpectedShutdown,

    /// <summary>The processor, memory or platform reported a hardware error it could not correct.</summary>
    HardwareErrorFatal,

    /// <summary>A hardware error the hardware corrected itself. One is not alarming; a run of them is a
    /// warning.</summary>
    HardwareErrorCorrected,

    /// <summary>An administrator asked this device's agent to collect its operating system log.</summary>
    LogsRequested,

    /// <summary>The agent sent the log back.</summary>
    LogsCollected,

    /// <summary>An administrator downloaded a collected log.</summary>
    LogsDownloaded,

    /// <summary>An administrator deleted a collected log, or cancelled a request that had not been picked up.</summary>
    LogsDeleted,

    /// <summary>The agent could not read the log, or never sent it back.</summary>
    LogsFailed,

    /// <summary>An administrator, or an import they ran, set or cleared the department, location, organization,
    /// model or assigned person recorded for this device.</summary>
    HostProfileChanged,

    /// <summary>An administrator pressed Reveal and read the full name and email of the person assigned to this
    /// device. Recorded with their name, because those are the only personal details Kintsugi keeps.</summary>
    AssignedPersonRevealed,

    /// <summary>The Windows agent freed space on the system drive (<c>disk_cleanup.rs</c>): by itself when the drive
    /// ran low or a Windows update repair waited for space, or because an administrator pressed "Free up space now".
    /// The detail says how much was freed and names every user profile and <c>C:\Users</c> folder it deleted.
    /// Reported through the host-health-events route but not a health event: the assessment never counts it.</summary>
    DiskCleanup,

    /// <summary>An administrator pressed Do now on a server (IP-1130): it patches, and restarts if it needs to, at its next
    /// check-in. <c>Actor</c> is who. Appended, never reordered: the admin UI reads this enum by name.</summary>
    ServerPatchRunRequested,

    /// <summary>An administrator revealed one of this device's BitLocker recovery passwords (IP-1158). <c>Actor</c> is who and
    /// <c>Detail</c> the protector ID and their reason. The lasting record is <c>BitLockerKeyReveal</c>, which outlives the host.</summary>
    BitLockerKeyRevealed,

    /// <summary>A BitLocker recovery password revealed earlier was replaced on the device (IP-1160): the agent added a new
    /// one, the server confirmed it holds it, and the old one is gone from the volume. <c>Detail</c> is the old key ID.
    /// Appended, never reordered: the admin UI reads this enum by name.</summary>
    BitLockerKeyRotated,

    /// <summary>An administrator pressed Rotate now on a device's local administrator password (IP-1272). <c>Actor</c> is who.
    /// Appended, never reordered: the admin UI reads this enum by name. This kind and the three after it are never pruned
    /// (<c>IHostEventRepository.DeleteOlderThanAsync</c>): who read a break-glass password is kept for good.</summary>
    LocalAdminRotateRequested,

    /// <summary>An administrator revealed a device's local administrator password (IP-1272). <c>Actor</c> is who and
    /// <c>Detail</c> the generation and their reason, never the password.</summary>
    LocalAdminPasswordRevealed,

    /// <summary>The agent set a new local administrator password and the server confirmed it holds it (IP-1272).
    /// <c>Detail</c> names the account and the generation id, never the password.</summary>
    LocalAdminPasswordRotated,

    /// <summary>The Windows agent deleted a legacy shared administrator account (IP-1272, slice 4). <c>Subject</c> is the
    /// account name.</summary>
    LocalAdminAccountRetired,
}
