/// One try to install the security agent (CrowdStrike Falcon) on a device.
class SecurityAgentInstall {
  const SecurityAgentInstall({
    required this.id,
    required this.provider,
    required this.version,
    required this.status,
    this.reason,
    this.error,
    this.attempts = 1,
    this.flaggedForIt = false,
    this.createdAtUtc,
    this.lastStartedUtc,
    this.installedUtc,
    this.verifiedUtc,
    this.restartRequired = false,
  });

  final String id;
  final String provider;
  final String version;

  /// queued, prechecks_failed, installing, installed, verified or failed.
  final String status;

  /// A short word such as `low_disk`. Null when there is none.
  final String? reason;

  /// The raw error text. Secondary detail only.
  final String? error;
  final int attempts;
  final bool flaggedForIt;
  final DateTime? createdAtUtc;
  final DateTime? lastStartedUtc;
  final DateTime? installedUtc;
  final DateTime? verifiedUtc;
  final bool restartRequired;
}
