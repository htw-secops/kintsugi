import 'package:equatable/equatable.dart';

/// Mirrors `LapsMode`. Sent as an ordinal, so this is the C# declaration order and new members are appended (IP-1272).
enum LapsMode {
  off('Off'),
  pilot('Pilot hosts'),
  all('All eligible hosts');

  const LapsMode(this.label);

  final String label;
}

/// Mirrors `LocalAdminPasswordStatus`, which the server sends by name.
enum LocalAdminGenerationStatus { pending, current, previous }

/// The fleet's local-administrator policy, mirroring `LapsSettingsDto` (IP-1272). The server signs it on every save; the
/// page never sees the public key, only its [keyFingerprint].
class LapsSettings extends Equatable {
  const LapsSettings({
    this.mode = LapsMode.off,
    this.pilotHostIds = const [],
    this.accountName = '',
    this.retireAccounts = const [],
    this.allowRetire = false,
    this.rotateAfterDays = 30,
    this.rotateAfterRevealHours = 24,
    this.kmsKeyVersion = '',
    this.keyAlgorithm = '',
    this.keyFingerprint = '',
    this.policySigned = false,
    this.updatedBy,
    this.updatedUtc,
  });

  final LapsMode mode;
  final List<String> pilotHostIds;
  final String accountName;
  final List<String> retireAccounts;

  /// The kill switch for deleting the retire list's accounts. Irreversible, so off until turned on.
  final bool allowRetire;
  final int rotateAfterDays;
  final int rotateAfterRevealHours;
  final String kmsKeyVersion;
  final String keyAlgorithm;
  final String keyFingerprint;
  final bool policySigned;
  final String? updatedBy;
  final DateTime? updatedUtc;

  @override
  List<Object?> get props => [
        mode, pilotHostIds, accountName, retireAccounts, allowRetire, rotateAfterDays, rotateAfterRevealHours,
        kmsKeyVersion, keyAlgorithm, keyFingerprint, policySigned, updatedBy, updatedUtc,
      ];
}

/// One generation of a host's password that a reveal can name. Never the password.
class LocalAdminGeneration extends Equatable {
  const LocalAdminGeneration({required this.generation, required this.status, required this.createdUtc, required this.accountName});

  /// What the reveal route takes: `current`, `previous` or `pending:<id>`.
  final String generation;
  final LocalAdminGenerationStatus status;
  final DateTime? createdUtc;
  final String accountName;

  String get label => switch (status) {
        LocalAdminGenerationStatus.current => 'Current',
        LocalAdminGenerationStatus.previous => 'Previous',
        LocalAdminGenerationStatus.pending => 'Pending (set on the PC but not yet confirmed)',
      };

  @override
  List<Object?> get props => [generation, status, createdUtc, accountName];
}

/// One host's local-administrator row and card, mirroring `HostLocalAdminDto`. **No password.**
class HostLocalAdmin extends Equatable {
  const HostLocalAdmin({
    required this.hostId,
    required this.hostname,
    required this.serialNumber,
    required this.enabled,
    required this.eligible,
    required this.state,
    required this.account,
    required this.lastRotatedUtc,
    required this.nextRotationUtc,
    required this.rotatePending,
    required this.proof,
    required this.consolePath,
    required this.localAdmins,
    required this.legacyPresent,
    required this.lastReportUtc,
    required this.lastError,
    required this.overdue,
    required this.generations,
  });

  final String hostId;
  final String hostname;
  final String serialNumber;
  final bool enabled;
  final bool eligible;
  final String state;
  final String account;
  final DateTime? lastRotatedUtc;
  final DateTime? nextRotationUtc;

  /// A rotation has been asked for (Rotate now, or a reveal's follow-up) and not yet done.
  final bool rotatePending;
  final String proof;
  final String consolePath;
  final List<String> localAdmins;
  final List<String> legacyPresent;
  final DateTime? lastReportUtc;
  final String? lastError;
  final bool overdue;
  final List<LocalAdminGeneration> generations;

  /// Local admins that are not the managed account: what the screen highlights.
  List<String> get otherAdmins => [
        for (final name in localAdmins)
          if (name.toLowerCase() != account.toLowerCase()) name,
      ];

  @override
  List<Object?> get props => [
        hostId, hostname, serialNumber, enabled, eligible, state, account, lastRotatedUtc, nextRotationUtc, rotatePending,
        proof, consolePath, localAdmins, legacyPresent, lastReportUtc, lastError, overdue, generations,
      ];
}

/// The answer to a reveal: the password, once. Held by the reveal dialog's cubit and nowhere else. Not `stringify`: its
/// `toString` is written by hand so a log or a test failure cannot print it.
class RevealedLocalAdminPassword extends Equatable {
  const RevealedLocalAdminPassword({
    required this.password,
    required this.account,
    required this.generation,
    required this.rotatesBy,
    required this.announced,
  });

  final String password;
  final String account;
  final String generation;
  final DateTime? rotatesBy;

  /// Whether the chat post went out. The reveal is recorded either way.
  final bool announced;

  @override
  List<Object?> get props => [password, account, generation, rotatesBy, announced];

  @override
  String toString() => 'RevealedLocalAdminPassword($account, $generation, [redacted])';
}
