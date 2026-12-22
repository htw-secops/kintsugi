import '../../domain/entities/falcon_repair_route.dart';
import '../../core/network/json_reader.dart';

/// Reads a `FalconRepairRouteDto`. Hand-mirrored — see `.claude/rules/hand-mirrored-dtos.md`. The state is a name; an
/// unknown one reads as the first, so a server that adds a state does not break the page.
FalconRepairRoute falconRepairRouteFromJson(Map<String, dynamic> json) => FalconRepairRoute(
      id: json['id'] as String? ?? '',
      state: FalconRepairRouteState.values.firstWhere(
        (s) => s.name.toLowerCase() == (json['state'] as String? ?? '').toLowerCase(),
        orElse: () => FalconRepairRouteState.requested,
      ),
      open: json['open'] as bool? ?? false,
      requestedAtUtc: dateTimeRequiredFromJson(json['requestedAtUtc']),
      stateChangedAtUtc: dateTimeRequiredFromJson(json['stateChangedAtUtc']),
      requestedBy: json['requestedBy'] as String? ?? '',
      lastError: json['lastError'] as String?,
      canClose: json['canClose'] as bool? ?? false,
      closedBy: json['closedBy'] as String?,
      closedAtUtc: json['closedAtUtc'] == null ? null : dateTimeRequiredFromJson(json['closedAtUtc']),
    );

/// Reads a `FalconRepairRouteStatusDto`.
FalconRepairStatus falconRepairStatusFromJson(Map<String, dynamic> json) => FalconRepairStatus(
      blocked: json['blocked'] as bool? ?? false,
      canStart: json['canStart'] as bool? ?? false,
      whyNot: json['whyNot'] as String?,
      route: json['route'] is Map<String, dynamic> ? falconRepairRouteFromJson(json['route'] as Map<String, dynamic>) : null,
    );

/// Reads a `FalconRepairScopesDto`.
FalconRepairScopes falconRepairScopesFromJson(Map<String, dynamic> json) => FalconRepairScopes(
      required: [for (final s in (json['required'] as List<dynamic>? ?? const [])) s as String],
      lastScopeProblem: json['lastScopeProblem'] as String?,
    );
