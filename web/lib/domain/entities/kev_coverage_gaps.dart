import 'package:equatable/equatable.dart';

/// The managed assessment and the register's enrolment check age independently.
class KevCoverageGaps extends Equatable {
  const KevCoverageGaps({
    required this.syncedAtUtc,
    required this.validUntilUtc,
    required this.available,
    required this.registerCurrent,
    required this.items,
  });

  final DateTime? syncedAtUtc;
  final DateTime? validUntilUtc;
  final bool available;
  final bool registerCurrent;
  final List<KevCoverageGap> items;

  @override
  List<Object?> get props => [syncedAtUtc, validUntilUtc, available, registerCurrent, items];
}

/// A device can have several gaps. Candidate CVEs include earlier detections
/// held for verification and cannot be counted as current findings.
class KevCoverageGap extends Equatable {
  const KevCoverageGap({
    required this.hostId,
    required this.hostname,
    required this.serial,
    required this.platform,
    required this.lastSeenUtc,
    required this.agentVersion,
    required this.reasons,
    required this.heldFindings,
    required this.candidateCves,
    required this.examples,
    this.storedChecks,
  });

  final String? hostId;
  final String? hostname;
  final String serial;
  final String? platform;
  final DateTime? lastSeenUtc;
  final String? agentVersion;
  final List<String> reasons;
  final int heldFindings;
  final List<String> candidateCves;
  final List<String> examples;
  final KevStoredChecks? storedChecks;

  /// A register record without a host is outside the managed fleet.
  bool get registerOnly => hostId == null;

  @override
  List<Object?> get props => [
    hostId,
    hostname,
    serial,
    platform,
    lastSeenUtc,
    agentVersion,
    reasons,
    heldFindings,
    candidateCves,
    examples,
    storedChecks,
  ];
}

class KevStoredChecks extends Equatable {
  const KevStoredChecks(this.applications, this.operatingSystems, this.packages, this.candidateCves);

  final int applications;
  final int operatingSystems;
  final int packages;
  final List<String> candidateCves;

  @override
  List<Object?> get props => [applications, operatingSystems, packages, candidateCves];
}
