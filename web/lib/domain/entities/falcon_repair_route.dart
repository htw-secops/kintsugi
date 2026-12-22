import 'package:equatable/equatable.dart';

/// Where a CrowdStrike repair route is. Mirrors `FalconRepairRouteState` on the server, which crosses the wire by name.
enum FalconRepairRouteState {
  requested('Requested'),
  unprotected('Setting up in Falcon'),
  protectionOff('Waiting for the PC to remove CrowdStrike'),
  uninstalled('CrowdStrike removed'),
  repairing('Windows repair running without CrowdStrike'),
  reinstalling('Putting CrowdStrike back'),
  verified('CrowdStrike is back'),
  cleanedUp('Done'),
  failed('Failed');

  const FalconRepairRouteState(this.label);

  final String label;
}

/// One route, started by an administrator's click on one PC. Mirrors `FalconRepairRouteDto`.
class FalconRepairRoute extends Equatable {
  const FalconRepairRoute({
    required this.id,
    required this.state,
    required this.open,
    required this.requestedAtUtc,
    required this.stateChangedAtUtc,
    required this.requestedBy,
    this.lastError,
    this.canClose = false,
    this.closedBy,
    this.closedAtUtc,
  });

  final String id;
  final FalconRepairRouteState state;
  final bool open;
  final DateTime requestedAtUtc;
  final DateTime stateChangedAtUtc;
  final String requestedBy;
  final String? lastError;

  /// An administrator can close it by hand: it failed, its clean-up is done, and CrowdStrike is not verified back.
  final bool canClose;

  /// Who closed it by hand, and when, while CrowdStrike was still not back. Null for a route that ended by itself.
  final String? closedBy;
  final DateTime? closedAtUtc;

  @override
  List<Object?> get props => [id, state, open, requestedAtUtc, stateChangedAtUtc, requestedBy, lastError, canClose, closedBy, closedAtUtc];
}

/// What the device page shows. Mirrors `FalconRepairRouteStatusDto`.
class FalconRepairStatus extends Equatable {
  const FalconRepairStatus({required this.blocked, required this.canStart, this.whyNot, this.route});

  /// A Windows failure on this PC names a CrowdStrike driver with 0xC1900101 (or a route is already open).
  final bool blocked;

  /// The button is offered.
  final bool canStart;
  final String? whyNot;
  final FalconRepairRoute? route;

  @override
  List<Object?> get props => [blocked, canStart, whyNot, route];
}

/// What the Falcon settings screen shows. Mirrors `FalconRepairScopesDto`.
class FalconRepairScopes extends Equatable {
  const FalconRepairScopes({required this.required, this.lastScopeProblem});

  final List<String> required;
  final String? lastScopeProblem;

  @override
  List<Object?> get props => [required, lastScopeProblem];
}
