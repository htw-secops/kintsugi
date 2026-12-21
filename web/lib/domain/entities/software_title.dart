import 'package:equatable/equatable.dart';

import 'application.dart';
import 'enums.dart';

/// The package managers a software title can name, with the operating system each one runs on.
///
/// Mirrors the managers `RecognizedPackageManager.SupportsActions` is true for, spelled the way
/// `PackageManagerCatalog` spells them (that casing is what the server canonicalises to). App Store
/// is deliberately absent: `mas install` needs the numeric track id and Kintsugi only holds the
/// bundle id — see "Software titles" in `src/CLAUDE.md`.
const softwarePackageManagers = <String, String>{
  'winget': 'Windows',
  'Chocolatey': 'Windows',
  'Homebrew': 'macOS',
  'Flatpak': 'Linux',
  'Snap': 'Linux',
};

/// The operating-system buckets a custom title can be written for (`PlatformBucket`'s constants).
const softwareOperatingSystems = ['Windows', 'macOS', 'Linux'];

/// A secret name the server will accept: `ScriptSecret`'s own rule, checked here only so the
/// screen can say so before the round trip. It is also the suffix of the `KINTSUGI_SECRET_<NAME>`
/// environment variable a script reads, which is why it is upper-case and shell-safe.
final softwareSecretNamePattern = RegExp(r'^[A-Z][A-Z0-9_]{0,63}$');

/// Whether a title of this mode and operating system may wait for the PC's printers: the server's
/// `SoftwareTitle.WhyCannotWaitForPrinters`, repeated so the dialogs offer the box only where it is allowed.
bool canWaitForPrinters(SoftwareMode? mode, String? operatingSystem) =>
    mode == SoftwareMode.prohibited && operatingSystem == 'Windows';

/// One row of the Software screen. Mirrors `SoftwareTitleDto`.
class SoftwareTitle extends Equatable {
  const SoftwareTitle({
    required this.id,
    required this.name,
    required this.platform,
    this.packageManager,
    this.packageId,
    this.detectAs,
    required this.mode,
    this.secretNames = const [],
    this.assignedToAll = false,
    this.assignedHostNames = const [],
    this.excludedHostNames = const [],
    this.compliantCount = 0,
    this.pendingCount = 0,
    this.failedCount = 0,
    this.notApplicableCount = 0,
    required this.scriptState,
    this.waitForPrinters = false,
    this.role = HostRole.endUserDevice,
  });

  final String id;
  final String name;

  /// The operating system the title's hosts run — always `Windows`, `macOS` or `Linux`, for both
  /// kinds of title (IP-880). [packageManager] is what says which kind it is.
  final String platform;

  /// Null for a custom title, whose script is an upgrade path of its own.
  final String? packageManager;
  final String? packageId;
  final String? detectAs;

  /// Null only when the server sent a mode this client does not know — shown as such rather than
  /// guessed, because guessing "Required" for an unknown mode and then saving the form would turn
  /// it into one.
  final SoftwareMode? mode;
  final List<String> secretNames;
  final bool assignedToAll;
  final List<String> assignedHostNames;

  /// Hosts an "every host" assignment leaves out (IP-1179), sorted. Empty unless [assignedToAll]. They are in none of
  /// the counts: the server treats an exempt host as not assigned.
  final List<String> excludedHostNames;
  final int compliantCount;
  final int pendingCount;
  final int failedCount;
  final int notApplicableCount;

  /// Null for a state this client does not know.
  final SoftwareScriptState? scriptState;

  /// The removal waits until each PC's printers are in place (IP-1092). Only ever true on a Prohibited
  /// Windows title; the server refuses it anywhere else.
  final bool waitForPrinters;

  /// The kind of host the title acts on (IP-1141): which side of the screen's switch it is listed on. Its counts are of
  /// hosts of this role only, and a host of the other role can never be assigned it.
  final HostRole role;

  /// "host" for an end-user title, "server" for a servers' one: how the assignment speaks of the hosts it reaches.
  String get hostNoun => role == HostRole.server ? 'server' : 'host';

  bool get isCustom => packageManager == null;

  /// What the Source column says.
  String get sourceLabel => packageManager ?? 'Custom';

  /// The operating system the title's hosts run. The server sends it as [platform] for every title.
  String get operatingSystem => platform;

  /// The hosts Run now asks to act: the server forces a run for those still pending *and* those
  /// whose last attempt failed, so a title whose every host failed can still be retried from here.
  int get runNowHostCount => pendingCount + failedCount;

  /// The manager's own platform bucket, which is where its one shared script lives on Upgrade
  /// Scripts. Null for a custom title.
  String? get managerBucket => packageManager == null ? null : 'pm:$packageManager';

  /// Whether this title is assigned to any host at all.
  bool get isAssigned => assignedToAll || assignedHostNames.isNotEmpty;

  @override
  List<Object?> get props => [
        id,
        name,
        platform,
        packageManager,
        packageId,
        detectAs,
        mode,
        secretNames,
        assignedToAll,
        assignedHostNames,
        excludedHostNames,
        compliantCount,
        pendingCount,
        failedCount,
        notApplicableCount,
        scriptState,
        waitForPrinters,
        role,
      ];
}

/// A script secret as the admin UI may see it: whether it has a value and who last set it, never
/// the value. Mirrors `ScriptSecretSummaryDto`; there is no field on the wire that could carry the
/// value, and this class deliberately has none either.
class ScriptSecretSummary extends Equatable {
  const ScriptSecretSummary({
    required this.name,
    required this.hasValue,
    this.updatedBy,
    this.updatedUtc,
  });

  final String name;
  final bool hasValue;
  final String? updatedBy;
  final DateTime? updatedUtc;

  @override
  List<Object?> get props => [name, hasValue, updatedBy, updatedUtc];
}

/// The whole Software screen: every admin call answers with this, so the screen never has to work
/// out what a change did to the counts.
class SoftwareOverview extends Equatable {
  const SoftwareOverview({this.titles = const [], this.secrets = const [], this.researchNote});

  final List<SoftwareTitle> titles;
  final List<ScriptSecretSummary> secrets;

  /// Only the Prohibit answer carries one (IP-1296): why the server did not start drafting the removal script, in a
  /// sentence. Null for every other answer, and when the research did start.
  final String? researchNote;

  @override
  List<Object?> get props => [titles, secrets, researchNote];
}

/// What "Run now" did: the forced runs requested, plus the screen re-read when the server sent it.
class SoftwareRunNowResult extends Equatable {
  const SoftwareRunNowResult({required this.result, this.overview});

  final ForcedPatchRunResult result;

  /// Null when the run-now answer carried only the counts; the caller re-reads the screen then.
  final SoftwareOverview? overview;

  @override
  List<Object?> get props => [result, overview];
}

/// One title the host page's Install software dialog lists. Mirrors `HostSoftwareTitleDto`.
class HostSoftwareTitle extends Equatable {
  const HostSoftwareTitle({
    required this.id,
    required this.name,
    this.packageManager,
    required this.mode,
    required this.assigned,
    required this.state,
    required this.scriptState,
  });

  final String id;
  final String name;
  final String? packageManager;

  /// Null for a mode this client does not know.
  final SoftwareMode? mode;

  /// Whether the title's assignment names this host. An unassigned title can still be installed here.
  final bool assigned;

  /// Null for a state this client does not know.
  final HostSoftwareState? state;
  final SoftwareScriptState? scriptState;

  /// Whether Install can be pressed: not already there, the host has the manager, and an agent will run the
  /// script. A second press while [HostSoftwareState.requested] is allowed; the server renews the request.
  bool get canInstall =>
      scriptState == SoftwareScriptState.ready &&
      state != null &&
      state != HostSoftwareState.installed &&
      state != HostSoftwareState.notApplicable;

  @override
  List<Object?> get props => [id, name, packageManager, mode, assigned, state, scriptState];
}

/// What the Add Software dialog produces. Mirrors the `POST /api/admin/software` body.
class SoftwareTitleDraft extends Equatable {
  const SoftwareTitleDraft({
    required this.name,
    this.packageManager,
    this.platform,
    this.packageId,
    this.detectAs,
    required this.mode,
    this.secretNames = const [],
    this.waitForPrinters = false,
    this.role = HostRole.endUserDevice,
  });

  final String name;

  /// Null for a custom title.
  final String? packageManager;

  /// The operating system, for a custom title only; a manager's title takes the manager's.
  final String? platform;
  final String? packageId;
  final String? detectAs;
  final SoftwareMode mode;
  final List<String> secretNames;

  /// See [SoftwareTitle.waitForPrinters]. The dialog offers it only where the server allows it.
  final bool waitForPrinters;

  /// The side of the switch the title is added on (IP-1141). Fixed once it exists.
  final HostRole role;

  Map<String, dynamic> toJson() => {
        'name': name,
        'packageManager': packageManager,
        'platform': packageManager == null ? platform : null,
        'packageId': packageId,
        'detectAs': detectAs,
        'mode': mode.wireName,
        'secretNames': secretNames,
        'waitForPrinters': waitForPrinters,
        'role': role.wireName,
      };

  @override
  List<Object?> get props => [name, packageManager, platform, packageId, detectAs, mode, secretNames, waitForPrinters, role];
}

/// What the Applications screen's Prohibit dialog shows for one application. Mirrors `ProhibitPreviewDto`: why it
/// cannot be prohibited ([refusal], with no [options]), or what prohibiting it would do on each OS that has it.
class ProhibitPreview extends Equatable {
  const ProhibitPreview({required this.applicationName, this.refusal, this.options = const []});

  final String applicationName;

  /// The server's sentence for a name that may not be prohibited; null when it may.
  final String? refusal;

  final List<ProhibitOption> options;

  @override
  List<Object?> get props => [applicationName, refusal, options];
}

/// What one click would do on one OS. Mirrors `ProhibitOptionDto`. Worked out on the server and never sent back: the
/// POST sends the name and the OS only, so the package id cannot be chosen from the browser.
class ProhibitOption extends Equatable {
  const ProhibitOption({
    required this.operatingSystem,
    required this.hostCount,
    required this.viaPackageManager,
    this.packageManager,
    this.packageId,
    required this.coveredHostCount,
    required this.outsideHostCount,
    required this.scriptState,
    this.existingTitleId,
  });

  final String operatingSystem;
  final int hostCount;

  /// `source` was "packageManager"; otherwise a custom title that runs the application's own script.
  final bool viaPackageManager;
  final String? packageManager;
  final String? packageId;
  final int coveredHostCount;

  /// Hosts that have it installed some other way, which the title will not remove.
  final int outsideHostCount;

  /// Null for a value this client does not know, which the dialog reads as not ready.
  final SoftwareScriptState? scriptState;

  /// A software title for this application and OS already exists.
  final String? existingTitleId;

  @override
  List<Object?> get props => [
        operatingSystem,
        hostCount,
        viaPackageManager,
        packageManager,
        packageId,
        coveredHostCount,
        outsideHostCount,
        scriptState,
        existingTitleId,
      ];
}
