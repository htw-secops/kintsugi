import '../../core/network/json_reader.dart';
import '../../domain/entities/cve_impact.dart';

/// Reads a `CveImpactDto`. Anything the server says that this does not know reads as the louder value: an unknown basis is
/// "assumed" and a missing verdict is a yes, so a newer server can never show a calmer answer than it gave.
ImpactBasis _basisFrom(Object? value) => switch (value) {
  'confirmed' => ImpactBasis.confirmed,
  'checked' => ImpactBasis.checked,
  _ => ImpactBasis.assumed,
};

/// Reads a `CveImpactListDto`, with the same rule: a no is believed only with basis `checked`.
List<CveImpactListItem> cveImpactListFromJson(Map<String, dynamic> json) =>
    listFromJson(json['items'], (e) {
      final basis = _basisFrom(e['basis']);
      return CveImpactListItem(
        cveId: e['cveId'] as String? ?? '',
        impacted: basis == ImpactBasis.checked
            ? (e['impacted'] as bool? ?? true)
            : true,
        basis: basis,
        reason: e['reason'] as String? ?? '',
        vendor: e['vendor'] as String?,
        product: e['product'] as String?,
        name: e['name'] as String?,
        listed: DateTime.tryParse(e['listedUtc'] as String? ?? ''),
        cvssScore: (e['cvssBaseScore'] as num?)?.toDouble(),
        listedBy: [for (final l in (e['listedBy'] as List?) ?? const []) '$l'],
      );
    });

CveImpact cveImpactFromJson(Map<String, dynamic> json) {
  final facts = (json['facts'] as Map<String, dynamic>?) ?? const {};
  final basis = switch (json['basis']) {
    'confirmed' => ImpactBasis.confirmed,
    'checked' => ImpactBasis.checked,
    _ => ImpactBasis.assumed,
  };
  // A no is only believed with its basis. Anything else is a yes.
  final impacted = basis == ImpactBasis.checked
      ? (json['impacted'] as bool? ?? true)
      : true;
  return CveImpact(
    cveId: json['cveId'] as String? ?? '',
    impacted: impacted,
    basis: basis,
    headline: json['headline'] as String? ?? '',
    reasons: (json['reasons'] as List? ?? const [])
        .whereType<String>()
        .toList(),
    evidence: listFromJson(
      json['evidence'],
      (e) => ImpactEvidence(
        source: e['source'] as String? ?? '',
        result: switch (e['result']) {
          'found' => ImpactResult.found,
          'clear' => ImpactResult.clear,
          _ => ImpactResult.notVisible,
        },
        detail: e['detail'] as String? ?? '',
      ),
    ),
    fixes: listFromJson(
      json['fixes'],
      (f) => ImpactFix(
        name: f['name'] as String? ?? '',
        version: f['version'] as String? ?? '',
        hostCount: (f['hostCount'] as num?)?.toInt() ?? 0,
        updateState: switch (f['updateState']) {
          'available' => ImpactUpdateState.available,
          'none' => ImpactUpdateState.none,
          _ => ImpactUpdateState.unknown,
        },
      ),
    ),
    requiredAction: json['requiredAction'] as String?,
    cvssScore: (facts['cvssBaseScore'] as num?)?.toDouble(),
    cvssSeverity: facts['cvssSeverity'] as String?,
    knownExploited: facts['knownExploited'] as bool? ?? false,
    kevDateAdded: DateTime.tryParse(facts['kevDateAddedUtc'] as String? ?? ''),
    firstSeen: DateTime.tryParse(facts['firstSeenUtc'] as String? ?? ''),
    vendor: facts['vendor'] as String?,
    product: facts['product'] as String?,
    name: facts['name'] as String?,
    summary: facts['summary'] as String?,
  );
}
