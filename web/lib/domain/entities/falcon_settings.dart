/// The CrowdStrike Falcon API link Kintsugi uses to read open known-exploited findings, and how the last sync went.
/// The secret is write-only: [hasClientSecret] only says one is stored.
class FalconSettings {
  const FalconSettings({
    required this.enabled,
    required this.clientId,
    required this.hasClientSecret,
    required this.isConfigured,
    this.lastSyncUtc,
    this.lastSyncStatus,
    this.lastSyncFindings,
    this.lastError,
  });

  final bool enabled;
  final String? clientId;
  final bool hasClientSecret;
  final bool isConfigured;
  final DateTime? lastSyncUtc;

  /// `ok` or `error`; null when no sync has run.
  final String? lastSyncStatus;
  final int? lastSyncFindings;
  final String? lastError;
}
