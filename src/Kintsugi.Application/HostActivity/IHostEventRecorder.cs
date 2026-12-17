namespace Kintsugi.Application.HostActivity;

/// <summary>
/// Writes to a host's activity timeline. Each method adds to the unit of work and leaves the
/// save to the calling handler, so an event is stored in the same transaction as the change it
/// describes — never one without the other.
/// </summary>
public interface IHostEventRecorder
{
    Task PatchNowRequestedAsync(Guid hostId, string subject, string actor, DateTimeOffset at, CancellationToken cancellationToken);

    Task PatchNowPickedUpAsync(Guid hostId, string subject, DateTimeOffset at, CancellationToken cancellationToken);

    Task ApplicationPatchedAsync(Guid hostId, string subject, string? fromVersion, string toVersion, DateTimeOffset at, CancellationToken cancellationToken);

    Task OperatingSystemPatchedAsync(Guid hostId, string subject, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Folds into the latest event when that is the same failure still going on.</summary>
    Task PatchFailedAsync(Guid hostId, string subject, string? installedVersion, string? attemptedVersion, string details, DateTimeOffset at, CancellationToken cancellationToken);

    Task FailureDismissedAsync(Guid hostId, string subject, string actor, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>An administrator asked for the device's log.</summary>
    Task LogsRequestedAsync(Guid hostId, string actor, string detail, DateTimeOffset at, CancellationToken cancellationToken);

    Task LogsCollectedAsync(Guid hostId, string detail, DateTimeOffset at, CancellationToken cancellationToken);

    Task LogsDownloadedAsync(Guid hostId, string actor, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>A collected log was deleted, or a request not yet picked up was cancelled.</summary>
    Task LogsDeletedAsync(Guid hostId, string actor, string what, DateTimeOffset at, CancellationToken cancellationToken);

    Task LogsFailedAsync(Guid hostId, string reason, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>An administrator, or an import they ran, changed the host's department, location, organization, model
    /// or assigned person. <paramref name="detail"/> names the fields, never their values.</summary>
    Task HostProfileChangedAsync(Guid hostId, string actor, string detail, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>An administrator pressed Do now on a server (IP-1130). <paramref name="detail"/> says what the server's mode
    /// is, so the timeline reads the same after the mode changes.</summary>
    Task ServerPatchRunRequestedAsync(Guid hostId, string actor, string detail, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>An administrator revealed the full name and email of the person assigned to the host.</summary>
    Task AssignedPersonRevealedAsync(Guid hostId, string actor, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>An administrator revealed one of the host's BitLocker recovery passwords (IP-1158). <paramref name="detail"/> is
    /// the protector ID and the reason, never the password.</summary>
    Task BitLockerKeyRevealedAsync(Guid hostId, string actor, string detail, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>A revealed BitLocker recovery password was replaced on the host (IP-1160). <paramref name="detail"/> names the
    /// old key ID, never a password. No actor: the agent did it, because a reveal asked.</summary>
    Task BitLockerKeyRotatedAsync(Guid hostId, string detail, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>An administrator pressed Rotate now on the host's local administrator password (IP-1272).</summary>
    Task LocalAdminRotateRequestedAsync(Guid hostId, string actor, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>An administrator revealed the host's local administrator password (IP-1272). <paramref name="detail"/> is the
    /// generation and the reason, never the password.</summary>
    Task LocalAdminPasswordRevealedAsync(Guid hostId, string actor, string detail, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>The agent set a new local administrator password and the server confirmed it (IP-1272). No actor.</summary>
    Task LocalAdminPasswordRotatedAsync(Guid hostId, string detail, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>The agent deleted a legacy shared administrator account (IP-1272). <paramref name="account"/> is its name.</summary>
    Task LocalAdminAccountRetiredAsync(Guid hostId, string account, DateTimeOffset at, CancellationToken cancellationToken);
}
