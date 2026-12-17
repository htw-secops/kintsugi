import 'package:equatable/equatable.dart';

import 'enums.dart';
import 'patch_failure.dart';

/// What a timeline line is about. Mirrors `HostEventKind`, which the server sends by name.
enum HostEventKind {
  patchNowRequested,
  patchNowPickedUp,
  applicationPatched,
  operatingSystemPatched,
  patchFailed,
  failureDismissed,
  unexpectedShutdown,
  hardwareErrorFatal,
  hardwareErrorCorrected,
  logsRequested,
  logsCollected,
  logsDownloaded,
  logsDeleted,
  logsFailed,

  /// An administrator set a host's department, location or organization (one by one, in bulk, or by an
  /// import). Appended after the others: the server sends kinds by name, but the ordinals stay stable.
  hostProfileChanged,

  /// An administrator pressed Reveal and saw the full name and email of the person a host is assigned to.
  assignedPersonRevealed,

  /// The Windows agent's disk clean-up ran, or was held back. The subject says what started it and the detail what it
  /// removed, naming each user profile it deleted.
  diskCleanup,

  /// An administrator pressed Do now on a server (IP-1130). Appended, as `HostEventKind` is on the server.
  serverPatchRunRequested,

  /// An administrator revealed one of the host's BitLocker recovery passwords (IP-1158). The detail is the key ID and
  /// their reason, never the password.
  bitLockerKeyRevealed,

  /// A revealed BitLocker recovery password was replaced on the device (IP-1160). The detail is the old key ID.
  bitLockerKeyRotated,

  /// An administrator pressed Rotate now on a device's local administrator password (IP-1272). Never pruned.
  localAdminRotateRequested,

  /// An administrator revealed a device's local administrator password (IP-1272). The detail is the generation and their
  /// reason, never the password.
  localAdminPasswordRevealed,

  /// The agent set a new local administrator password and the server confirmed it holds it (IP-1272).
  localAdminPasswordRotated,

  /// The Windows agent deleted a legacy shared administrator account (IP-1272).
  localAdminAccountRetired;

  /// The filter tab it falls under.
  HostEventGroup get group => switch (this) {
        HostEventKind.patchFailed => HostEventGroup.failures,
        HostEventKind.unexpectedShutdown ||
        HostEventKind.hardwareErrorFatal ||
        HostEventKind.hardwareErrorCorrected ||
        HostEventKind.diskCleanup =>
          HostEventGroup.health,
        HostEventKind.applicationPatched || HostEventKind.operatingSystemPatched => HostEventGroup.patched,
        _ => HostEventGroup.adminActions,
      };
}

enum HostEventGroup {
  failures('Failures'),
  health('Health'),
  patched('Patched'),
  adminActions('Admin actions');

  const HostEventGroup(this.label);

  final String label;
}

/// One line of a host's timeline. Mirrors `HostEventDto`.
class HostEvent extends Equatable {
  const HostEvent({
    required this.id,
    required this.occurredUtc,
    required this.kind,
    required this.subject,
    required this.fromVersion,
    required this.toVersion,
    required this.actor,
    required this.detail,
    required this.count,
  });

  final String id;
  final DateTime occurredUtc;
  final HostEventKind kind;

  /// An application name, or "Windows", "macOS" or "Linux".
  final String subject;
  final String? fromVersion;
  final String? toVersion;

  /// The administrator who caused it, or null when the host's agent did.
  final String? actor;

  /// Captured install output or an explanation.
  final String? detail;

  /// More than one for a failure that kept happening, folded into this line.
  final int count;

  /// The sentence the timeline shows.
  String get summary {
    final versions = fromVersion != null && toVersion != null ? ' $fromVersion → $toVersion' : '';
    return switch (kind) {
      HostEventKind.patchNowRequested => 'Patch now requested for $subject',
      HostEventKind.patchNowPickedUp => 'The host picked up the Patch now request for $subject',
      HostEventKind.applicationPatched => 'Patched $subject$versions',
      HostEventKind.operatingSystemPatched => 'Patched $subject',
      HostEventKind.patchFailed =>
        count > 1 ? 'Failed to install $subject ($count tries)' : 'Failed to install $subject',
      HostEventKind.failureDismissed => 'Dismissed the failure for $subject',
      HostEventKind.unexpectedShutdown => 'Shut down without being asked ($subject)',
      HostEventKind.hardwareErrorFatal => 'Fatal hardware error ($subject)',
      HostEventKind.hardwareErrorCorrected => 'Corrected hardware error ($subject)',
      HostEventKind.logsRequested => 'Logs requested from the device',
      HostEventKind.logsCollected => 'The device sent its logs',
      HostEventKind.logsDownloaded => 'Logs downloaded',
      HostEventKind.logsDeleted => 'Logs deleted',
      HostEventKind.logsFailed => 'The device could not send its logs',
      HostEventKind.hostProfileChanged => 'Profile changed',
      HostEventKind.assignedPersonRevealed => 'Assigned person revealed',
      HostEventKind.diskCleanup => subject.isEmpty ? 'Disk clean-up' : subject,
      HostEventKind.serverPatchRunRequested => 'Do now requested',
      HostEventKind.bitLockerKeyRevealed => 'BitLocker recovery key revealed',
      HostEventKind.bitLockerKeyRotated => 'Revealed BitLocker recovery key replaced',
      HostEventKind.localAdminRotateRequested => 'Local administrator password rotation requested',
      HostEventKind.localAdminPasswordRevealed => 'Local administrator password revealed',
      HostEventKind.localAdminPasswordRotated => 'Local administrator password rotated',
      HostEventKind.localAdminAccountRetired => 'Retired the old local administrator $subject',
    };
  }

  @override
  List<Object?> get props => [id, occurredUtc, kind, subject, fromVersion, toVersion, actor, detail, count];
}

/// An update waiting on the host. Mirrors `PendingUpdateDto`.
class PendingUpdate extends Equatable {
  const PendingUpdate({
    required this.name,
    required this.isOperatingSystem,
    required this.currentVersion,
    required this.availableVersion,
    required this.failed,
    this.isFeatureUpgrade = false,
    this.note,
    this.installing = false,
    this.retryPausedSince,
  });

  final String name;

  /// The Windows updates Patch now installs. Never a feature upgrade, which Patch now does not install, though it lifts
  /// the wait after a failed try ([retryPausedSince]).
  final bool isOperatingSystem;
  final String? currentVersion;
  final String? availableVersion;

  /// An open failure exists for it.
  final bool failed;

  /// A Windows release the agent is moving the host to ("Windows 11, version 26H2"), installed by the agent on its
  /// own once the ordinary updates are in. See `GetHostActivityQueryHandler.FeatureUpgradeRow`.
  final bool isFeatureUpgrade;

  /// Where a feature upgrade stands, in the agent's words: why it waits, or that it is installing.
  final String? note;

  /// A feature upgrade the agent is installing now.
  final bool installing;

  /// When a feature upgrade's last try failed, while the agent waits three days before trying again. Patch now lifts
  /// that wait, so the page offers it. Null otherwise, and from an agent too old to lift it.
  final DateTime? retryPausedSince;

  @override
  List<Object?> get props =>
      [name, isOperatingSystem, currentVersion, availableVersion, failed, isFeatureUpgrade, note, installing, retryPausedSince];
}

/// Everything the host activity page shows. Mirrors `HostActivityDto`.
class HostActivity extends Equatable {
  const HostActivity({
    required this.hostId,
    required this.hostname,
    required this.operatingSystem,
    required this.agentVersion,
    required this.status,
    required this.lastSeenUtc,
    required this.retentionMonths,
    required this.events,
    required this.pendingUpdates,
    required this.openFailures,
    required this.lastPatchedUtc,
    required this.patchedLast30Days,
    this.restartRequiredSinceUtc,
    this.restartRequiredBecause,
    this.lastLoggedInUser,
    this.recoveryKeyNotEscrowed = false,
  });

  final String hostId;
  final String hostname;
  final String? operatingSystem;
  final String? agentVersion;
  final HostStatus status;
  final DateTime? lastSeenUtc;
  final int retentionMonths;
  final List<HostEvent> events;
  final List<PendingUpdate> pendingUpdates;
  final List<PatchFailure> openFailures;
  final DateTime? lastPatchedUtc;
  final int patchedLast30Days;

  /// When the host first said it needs a restart, or null. See `HostSummary.restartRequiredSinceUtc`.
  final DateTime? restartRequiredSinceUtc;
  final String? restartRequiredBecause;

  /// Who was logged on at the last check-in that found anybody. See `HostSummary.lastLoggedInUser`.
  final String? lastLoggedInUser;

  /// `HostActivityDto.recoveryKeyEscrow` is `missing` (IP-1158): BitLocker is on or suspended on this Windows PC and
  /// Kintsugi holds no current recovery key. The host page's "Key not escrowed".
  final bool recoveryKeyNotEscrowed;

  /// Tries across the open failures, which is the number worth showing: one failure that has
  /// happened five times is five failed tries.
  int get failedTries => openFailures.fold(0, (sum, f) => sum + f.failureCount);

  bool get isWindows => operatingSystem?.toLowerCase().contains('windows') ?? false;

  /// macOS keeps Jamf LAPS for its local administrator, so the host page shows no local-admin card there (IP-1272).
  bool get isMac => operatingSystem?.toLowerCase().contains('mac') ?? false;

  @override
  List<Object?> get props => [
        hostId, hostname, operatingSystem, agentVersion, status, lastSeenUtc, retentionMonths,
        events, pendingUpdates, openFailures, lastPatchedUtc, patchedLast30Days,
        restartRequiredSinceUtc, restartRequiredBecause, lastLoggedInUser, recoveryKeyNotEscrowed,
      ];
}
