import '../../core/network/api_exception.dart';
import '../../core/network/json_reader.dart';
import '../../domain/entities/kev_coverage_gaps.dart';

const _incomplete = ApiException('The server returned an incomplete KEV coverage review.');

/// Never silently drop malformed rows or turn an unreadable list into an empty
/// review. Preserve new reason codes so that they can be shown and filtered.
KevCoverageGaps kevCoverageGapsFromJson(Object? raw) {
  if (raw is! Map<String, dynamic>) throw _incomplete;
  if (raw case {'available': bool available, 'registerCurrent': bool registerCurrent, 'items': List items}) {
    return KevCoverageGaps(
      syncedAtUtc: dateTimeFromJson(raw['syncedAtUtc'])?.toUtc(),
      validUntilUtc: dateTimeFromJson(raw['validUntilUtc'])?.toUtc(),
      available: available,
      registerCurrent: registerCurrent,
      items: items.map(_gap).toList(growable: false),
    );
  }
  throw _incomplete;
}

KevCoverageGap _gap(Object? row) {
  if (row is! Map<String, dynamic>) throw _incomplete;
  final serial = row['serial'];
  final held = row['heldFindings'];
  if (serial is! String || held is! int || held < 0) throw _incomplete;

  String? optional(String key) {
    final value = row[key];
    if (value == null) return null;
    if (value is! String) throw _incomplete;
    return value.trim().isEmpty ? null : value.trim();
  }

  List<String> strings(String key) {
    final list = row[key];
    if (list is! List) throw _incomplete;
    return [
      for (final value in list)
        if (value is String && value.trim().isNotEmpty) value.trim() else throw _incomplete,
    ];
  }

  final candidates = strings('candidateCves');
  final checks = row['storedChecks'];
  KevStoredChecks? stored;
  if (checks != null) {
    if (checks
        case {
          'applications': int apps,
          'operatingSystems': int systems,
          'packages': int packages,
          'candidateCves': List ids,
        }
        when apps >= 0 && systems >= 0 && packages >= 0 && (apps + systems + packages > 0 || ids.isNotEmpty)) {
      stored = KevStoredChecks(apps, systems, packages, [
        for (final id in ids)
          if (id is String && candidates.contains(id)) id else throw _incomplete,
      ]);
    } else {
      throw _incomplete;
    }
  }
  return KevCoverageGap(
    hostId: optional('hostId'),
    hostname: optional('hostname'),
    serial: serial.trim(),
    platform: optional('platform'),
    lastSeenUtc: dateTimeFromJson(row['lastSeenUtc'])?.toUtc(),
    agentVersion: optional('agentVersion'),
    reasons: strings('reasons'),
    heldFindings: held,
    candidateCves: candidates,
    examples: strings('examples'),
    storedChecks: stored,
  );
}
