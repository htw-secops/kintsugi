import 'package:equatable/equatable.dart';

/// How solid the verdict is. Mirrors `CveImpactBasis`.
enum ImpactBasis { confirmed, assumed, checked }

/// What one source of evidence said. Mirrors `ImpactEvidenceResult`.
enum ImpactResult { found, clear, notVisible }

class ImpactEvidence extends Equatable {
  const ImpactEvidence({
    required this.source,
    required this.result,
    required this.detail,
  });

  final String source;
  final ImpactResult result;
  final String detail;

  @override
  List<Object?> get props => [source, result, detail];
}

/// Wire names: `available`, `none`, `unknown` (anything else reads as unknown, so a newer server never claims a fix is missing).
enum ImpactUpdateState { available, none, unknown }

class ImpactFix extends Equatable {
  const ImpactFix({
    required this.name,
    required this.version,
    required this.hostCount,
    this.updateState = ImpactUpdateState.unknown,
  });

  final String name;
  final String version;
  final int hostCount;

  /// Whether Kintsugi knows of a newer version of this application. [ImpactUpdateState.none] says it found none, not that
  /// the vendor has none, so the screen words it that way.
  final ImpactUpdateState updateState;

  @override
  List<Object?> get props => [name, version, hostCount, updateState];
}

/// The answer to "are we impacted by this CVE?". Mirrors `CveImpactDto`. [impacted] is a plain yes or no, and a no only
/// ever comes with [ImpactBasis.checked].
class CveImpact extends Equatable {
  const CveImpact({
    required this.cveId,
    required this.impacted,
    required this.basis,
    required this.headline,
    required this.reasons,
    required this.evidence,
    required this.fixes,
    required this.requiredAction,
    required this.cvssScore,
    required this.cvssSeverity,
    required this.knownExploited,
    required this.kevDateAdded,
    required this.firstSeen,
    required this.vendor,
    required this.product,
    required this.name,
    required this.summary,
  });

  final String cveId;
  final bool impacted;
  final ImpactBasis basis;
  final String headline;

  /// Why a yes is only assumed. Empty for a confirmed or checked verdict.
  final List<String> reasons;
  final List<ImpactEvidence> evidence;
  final List<ImpactFix> fixes;
  final String? requiredAction;
  final double? cvssScore;
  final String? cvssSeverity;
  final bool knownExploited;
  final DateTime? kevDateAdded;
  final DateTime? firstSeen;
  final String? vendor;
  final String? product;
  final String? name;
  final String? summary;

  @override
  List<Object?> get props => [
    cveId,
    impacted,
    basis,
    headline,
    reasons,
    evidence,
    fixes,
    requiredAction,
    cvssScore,
    cvssSeverity,
    knownExploited,
    kevDateAdded,
    firstSeen,
    vendor,
    product,
    name,
    summary,
  ];
}

/// One row of the recently-listed tab. Mirrors `CveImpactListItemDto`.
class CveImpactListItem extends Equatable {
  const CveImpactListItem({
    required this.cveId,
    required this.impacted,
    required this.basis,
    required this.reason,
    required this.vendor,
    required this.product,
    required this.name,
    required this.listed,
    required this.cvssScore,
    this.listedBy = const [],
  });

  final String cveId;
  final bool impacted;
  final ImpactBasis basis;
  final String reason;
  final String? vendor;
  final String? product;
  final String? name;
  final DateTime? listed;
  final double? cvssScore;

  /// The exploited-CVE lists that name it: `CISA`, `VulnCheck`, or both.
  final List<String> listedBy;

  @override
  List<Object?> get props => [
    cveId,
    impacted,
    basis,
    reason,
    vendor,
    product,
    name,
    listed,
    cvssScore,
    listedBy,
  ];
}
