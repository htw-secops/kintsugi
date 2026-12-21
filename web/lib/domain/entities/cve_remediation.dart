import 'package:equatable/equatable.dart';

import 'enums.dart';

/// Where one host stands on one affected application or operating system. Mirrors `RemediationStatus`, which goes on the
/// wire by name. An unknown name from a newer server reads as [noFixYet], the louder one.
enum RemediationStatus {
  patchNowRaised,
  patchingOnSchedule,
  distributionUpdates,
  offline,
  inMaintenance,
  waitingForSignature,
  scriptFailing,
  notResearched,
  noUpgradePath,
  managedElsewhere,
  perUserInstall,
  serverWindow,
  diskFull,
  noFixYet,
  reviewFix;

  /// A Kintsugi fix is on its way. Everything else needs containment (`CveRemediationPlanner.IsPatchable`).
  bool get isPatchable =>
      this == patchNowRaised || this == patchingOnSchedule || this == distributionUpdates || this == offline;
}

/// Where a containment step comes from. Mirrors `ContainmentBasis`; an unknown name reads as [kintsugi].
enum ContainmentBasis {
  cisa,
  cvssVector,
  kintsugi;

  String get label => switch (this) {
        ContainmentBasis.cisa => 'CISA',
        ContainmentBasis.cvssVector => 'From the CVSS score',
        ContainmentBasis.kintsugi => 'Kintsugi',
      };
}

/// What Kintsugi is doing about one CVE and what to do about what it cannot fix. Mirrors `CveRemediationDto`.
class CveRemediation extends Equatable {
  const CveRemediation({
    required this.cveId,
    required this.automaticallyForced,
    required this.forcedFromUtc,
    required this.subjects,
    required this.patchNowHostCount,
    required this.needsContainment,
    required this.steps,
    required this.references,
    required this.draft,
    required this.draftExpected,
    this.usesDetectionClock = false,
    this.coverageIncomplete = false,
  });

  final String cveId;

  /// Eligibility still requires current evidence and a verified fix.
  final bool automaticallyForced;
  final DateTime? forcedFromUtc;
  final bool usesDetectionClock;
  final bool coverageIncomplete;
  final List<SubjectRemediation> subjects;

  /// Hosts a Patch now would act on.
  final int patchNowHostCount;
  final bool needsContainment;
  final List<ContainmentStep> steps;
  final List<CveReference> references;

  /// The AI's cited draft, display-only. Null until the hourly pass has written one.
  final ContainmentDraft? draft;
  final bool draftExpected;

  @override
  List<Object?> get props => [
        cveId,
        automaticallyForced,
        forcedFromUtc,
        usesDetectionClock,
        coverageIncomplete,
        subjects,
        patchNowHostCount,
        needsContainment,
        steps,
        references,
        draft,
        draftExpected,
      ];
}

class SubjectRemediation extends Equatable {
  const SubjectRemediation({
    required this.subjectKind,
    required this.displayName,
    required this.version,
    required this.statuses,
  });

  final VulnerabilitySubjectKind subjectKind;
  final String displayName;
  final String version;
  final List<RemediationCount> statuses;

  @override
  List<Object?> get props => [subjectKind, displayName, version, statuses];
}

class RemediationCount extends Equatable {
  const RemediationCount({required this.status, required this.hostCount, required this.owner, this.hosts = const []});

  final RemediationStatus status;
  final int hostCount;

  /// Only for [RemediationStatus.managedElsewhere].
  final String? owner;

  /// The hosts counted, by hostname. Empty for a distribution-package count (counted by package triple, no per-host rows)
  /// and for a server older than this field.
  final List<RemediationHost> hosts;

  @override
  List<Object?> get props => [status, hostCount, owner, hosts];
}

/// One host behind a [RemediationCount]. Mirrors `RemediationHostDto`. Only the assigned person's short name is ever sent:
/// the full name is the audited Reveal path.
class RemediationHost extends Equatable {
  const RemediationHost({
    required this.hostId,
    required this.hostname,
    this.lastLoggedInUser,
    this.assignedShortName,
    this.lastSeenUtc,
    this.assetStatus,
  });

  final String hostId;
  final String hostname;
  final String? lastLoggedInUser;
  final String? assignedShortName;
  final DateTime? lastSeenUtc;

  /// The asset register's status for the device, null when the register has no record of it.
  final String? assetStatus;

  @override
  List<Object?> get props => [hostId, hostname, lastLoggedInUser, assignedShortName, lastSeenUtc, assetStatus];
}

class ContainmentStep extends Equatable {
  const ContainmentStep({required this.text, required this.basis});

  final String text;
  final ContainmentBasis basis;

  @override
  List<Object?> get props => [text, basis];
}

class CveReference extends Equatable {
  const CveReference({required this.url, required this.tags});

  final String url;
  final List<String> tags;

  @override
  List<Object?> get props => [url, tags];
}

/// An AI-written draft: advice to be checked against the sources it cites, never acted on by Kintsugi.
class ContainmentDraft extends Equatable {
  const ContainmentDraft({required this.steps, required this.sources, required this.draftedUtc, required this.model});

  final List<String> steps;
  final List<String> sources;
  final DateTime draftedUtc;
  final String? model;

  @override
  List<Object?> get props => [steps, sources, draftedUtc, model];
}
