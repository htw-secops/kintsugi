import 'package:equatable/equatable.dart';

import 'enums.dart';

/// One (host, application) upgrade that ran on a managed host and failed. Mirrors
/// `PatchFailureDto`.
///
/// One row per (host, application) rather than per attempt: a broken script fails again every patch
/// cycle, so repeats fold into [failureCount] and move [lastFailedUtc] instead of piling up. See
/// `Kintsugi.Domain.Entities.PatchFailure`.
class PatchFailure extends Equatable {
  const PatchFailure({
    required this.id,
    required this.hostId,
    required this.hostname,
    required this.serialNumber,
    required this.applicationName,
    required this.platform,
    required this.installedVersion,
    required this.attemptedVersion,
    required this.details,
    required this.firstFailedUtc,
    required this.lastFailedUtc,
    required this.failureCount,
    required this.resolution,
    required this.resolvedUtc,
    required this.hasScript,
    required this.scriptSigned,
    required this.method,
    required this.canFix,
    this.isOperatingSystemUpdate = false,
    this.displayName,
    this.causeTitle,
    this.causeExplanation,
    this.suggestedFix,
    this.lastVerifiedUtc,
    this.failureCategory,
    this.failureSignature,
    this.sameFailureCount = 1,
    this.repairDraftedUtc,
    this.kintsugiRepairing = false,
    this.exploitedCves = const [],
  });

  final String id;
  final String hostId;
  final String hostname;
  final String? serialNumber;
  final String applicationName;

  /// The upgrade path's platform bucket — an OS (`macOS`, `Windows`, `Linux`) or a package manager
  /// (`pm:Homebrew`, ...) — resolved server-side when the failure was reported. Null when nothing
  /// resolved, which is what makes [canFix] false.
  final String? platform;

  final String? installedVersion;
  final String? attemptedVersion;

  /// The failing command's exit status and captured output, truncated by the agent before sending.
  final String details;

  final DateTime firstFailedUtc;

  /// The date the screen shows and sorts on: whether the problem is still live.
  final DateTime lastFailedUtc;

  final int failureCount;
  final PatchFailureResolution resolution;
  final DateTime? resolvedUtc;

  final bool hasScript;
  final bool scriptSigned;
  final UpgradeMethod method;

  /// Whether the fix panel can be offered at all. Computed server-side, from a join this client
  /// cannot see — deriving it here would be a second copy free to disagree, exactly as with
  /// `UpgradePathSummary.statusKey`.
  final bool canFix;

  /// Whether this is a failed operating system update (Windows Update, macOS `softwareupdate`, a
  /// distribution's package manager) rather than an application. The three agents file those under
  /// the names `Windows`, `macOS` and `Linux`; the server recognises them, so this client does not
  /// keep a list of its own.
  final bool isOperatingSystemUpdate;

  /// "Windows Update" rather than a bare "Windows". Null for an application.
  final String? displayName;

  /// Why an operating system update failed, in a few words, read from the output by the server.
  final String? causeTitle;
  final String? causeExplanation;

  /// What to do about it. Null for an application.
  final String? suggestedFix;

  /// When the server last compared this failure with the host's inventory, or null if it never has.
  final DateTime? lastVerifiedUtc;

  /// The server's short reason class (`BlockedByPolicy`, `NetworkOrCertificate`, `PermissionDenied`, `DiskSpace`,
  /// `FileInUse`, `PackageSourceUnavailable`, `NoApplicableUpdate`, `ScriptError`), or null.
  final String? failureCategory;

  /// A fingerprint of the error text with versions, paths and user names stripped, so the same
  /// problem on many devices carries the same one. Null from an older server.
  final String? failureSignature;

  /// How many outstanding failures share [failureSignature], this one included. 1 from an older server.
  final int sameFailureCount;

  /// When Kintsugi drafted a repair for this path's script in the background, waiting for a person
  /// to sign it. Null when none is waiting (or from an older server).
  final DateTime? repairDraftedUtc;

  /// The agent is still repairing this operating system update by itself (DISM, an in-place repair
  /// install, ...), so it is not yet a person's to fix. Decided server-side from the agent's own
  /// output (`OperatingSystemUpdateFailure.IsKintsugiRepairing`). False from an older server.
  final bool kintsugiRepairing;

  /// The exploited CVEs signing this row's draft lets Kintsugi patch. Empty when there are none, the row has no draft, or
  /// the server is older.
  final List<String> exploitedCves;

  /// Outstanding, and nothing Kintsugi can still try by itself: the queue a person works.
  bool get needsAPerson => isOutstanding && !kintsugiRepairing;

  /// Whether the row offers "Repair drafted": a draft is waiting, and the failure is still live on a
  /// script the AI may repair. A package manager's script is never drafted, and a settled row has
  /// nothing left to repair.
  bool get hasRepairDraft => repairDraftedUtc != null && isOutstanding && canFix && !isPackageManagerManaged;

  /// [failureCategory] in plain words, or null when there is none.
  String? get categoryLabel => switch (failureCategory) {
        'BlockedByPolicy' => 'Blocked by policy on the PC',
        'NetworkOrCertificate' => 'Network / SSL',
        'PermissionDenied' => 'Permission denied',
        'DiskSpace' => 'Disk space',
        'FileInUse' => 'File in use',
        'PackageSourceUnavailable' => 'Package source unavailable',
        'NoApplicableUpdate' => 'No applicable update',
        'ScriptError' => 'Script error',
        _ => null,
      };

  bool get isFalsePositive => resolution == PatchFailureResolution.falsePositiveAutoResolved;

  /// What the row is called on screen.
  String get title => displayName ?? applicationName;

  bool get isOutstanding => resolution == PatchFailureResolution.outstanding;

  /// Whether a package manager owns this installation, read off the bucket's own `pm:` prefix (see
  /// `PlatformBucket.ForPackageManager`).
  ///
  /// It decides what the fix panel can offer. A package manager's script is one fixed text shared
  /// by *every* row of that bucket — the server writes it, no AI is involved, and rewriting it on
  /// the back of one host's failure would change what the whole fleet runs. So AI repair is not
  /// offered for these; editing and re-signing the script is, exactly as on the Currently Installed
  /// screen. The screen says which of the two it is rather than leaving the missing button to be
  /// noticed.
  bool get isPackageManagerManaged => platform?.startsWith('pm:') ?? false;

  /// Whether this is a one-off or something that has been failing on a schedule — which is most of
  /// what tells a blip from a broken script.
  bool get isRepeating => failureCount > 1;

  @override
  List<Object?> get props => [
        id,
        hostId,
        hostname,
        serialNumber,
        applicationName,
        platform,
        installedVersion,
        attemptedVersion,
        details,
        firstFailedUtc,
        lastFailedUtc,
        failureCount,
        resolution,
        resolvedUtc,
        hasScript,
        scriptSigned,
        method,
        canFix,
        lastVerifiedUtc,
        failureCategory,
        failureSignature,
        sameFailureCount,
        repairDraftedUtc,
        kintsugiRepairing,
        exploitedCves,
      ];
}

/// The repair Kintsugi drafted for a failing script, beside the script it would replace. Mirrors
/// `PatchFailureRepairDraftDto`. Read when a "Repair drafted" row is opened.
class PatchFailureRepairDraft extends Equatable {
  const PatchFailureRepairDraft({
    required this.applicationName,
    required this.platform,
    required this.currentScript,
    required this.currentScriptSigned,
    required this.candidateScript,
    required this.candidateNotes,
    required this.candidateDraftedUtc,
  });

  final String applicationName;
  final String platform;

  /// The script agents run now. Null only if it has since gone, which also drops the draft.
  final String? currentScript;
  final bool currentScriptSigned;

  /// The draft. Signing sends the SHA-256 of exactly this text.
  final String candidateScript;

  /// What the AI says it changed and why.
  final String? candidateNotes;
  final DateTime candidateDraftedUtc;

  @override
  List<Object?> get props =>
      [applicationName, platform, currentScript, currentScriptSigned, candidateScript, candidateNotes, candidateDraftedUtc];
}

/// What "Re-verify now" did: how many outstanding failures were compared with the last inventory
/// each host sent, and how many of those were closed as false positives.
class ReverifyResult extends Equatable {
  const ReverifyResult({required this.checked, required this.resolved});

  final int checked;
  final int resolved;

  @override
  List<Object?> get props => [checked, resolved];
}
