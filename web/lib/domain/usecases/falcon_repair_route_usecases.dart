import '../entities/falcon_repair_route.dart';
import '../repositories/repositories.dart';

/// Whether a PC's repair is blocked by CrowdStrike, and its route if there is one.
class GetFalconRepairStatus {
  const GetFalconRepairStatus(this._repository);

  final FalconRepairRouteRepository _repository;

  Future<FalconRepairStatus> call(String hostId) => _repository.status(hostId);
}

/// An administrator's click: remove CrowdStrike from this one PC for the repair install, and put it back.
class StartFalconRepairRoute {
  const StartFalconRepairRoute(this._repository);

  final FalconRepairRouteRepository _repository;

  Future<FalconRepairRoute> call(String hostId) => _repository.start(hostId);
}

/// The two Falcon scopes a route needs, and the last time one was missing.
class GetFalconRepairScopes {
  const GetFalconRepairScopes(this._repository);

  final FalconRepairRouteRepository _repository;

  Future<FalconRepairScopes> call() => _repository.scopes();
}

/// An administrator stops the route on one PC. Whatever it had taken off is put back by the server.
class CancelFalconRepairRoute {
  const CancelFalconRepairRoute(this._repository);

  final FalconRepairRouteRepository _repository;

  Future<FalconRepairRoute> call(String hostId) => _repository.cancel(hostId);
}

/// An administrator closes a failed route that can never finish. CrowdStrike may still be missing from that PC.
class CloseFalconRepairRoute {
  const CloseFalconRepairRoute(this._repository);

  final FalconRepairRouteRepository _repository;

  Future<FalconRepairRoute> call(String hostId) => _repository.close(hostId);
}
