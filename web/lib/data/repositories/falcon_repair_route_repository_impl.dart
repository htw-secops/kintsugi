import '../../core/network/api_client.dart';
import '../../domain/entities/falcon_repair_route.dart';
import '../../domain/repositories/repositories.dart';
import '../models/falcon_repair_route_mapper.dart';

/// Talks to `/api/admin/hosts/{id}/falcon-repair-route` and `/api/admin/falcon-repair-route-scopes`.
class FalconRepairRouteRepositoryImpl implements FalconRepairRouteRepository {
  const FalconRepairRouteRepositoryImpl(this._api);

  final ApiClient _api;

  static String _route(String hostId) => '/api/admin/hosts/${Uri.encodeComponent(hostId)}/falcon-repair-route';

  @override
  Future<FalconRepairStatus> status(String hostId) async =>
      falconRepairStatusFromJson(await _api.getJson(_route(hostId)) as Map<String, dynamic>);

  @override
  Future<FalconRepairRoute> start(String hostId) async =>
      falconRepairRouteFromJson(await _api.postJson(_route(hostId)) as Map<String, dynamic>);

  @override
  Future<FalconRepairRoute> cancel(String hostId) async =>
      falconRepairRouteFromJson(await _api.postJson('${_route(hostId)}/cancel') as Map<String, dynamic>);

  @override
  Future<FalconRepairRoute> close(String hostId) async =>
      falconRepairRouteFromJson(await _api.postJson('${_route(hostId)}/close') as Map<String, dynamic>);

  @override
  Future<FalconRepairScopes> scopes() async =>
      falconRepairScopesFromJson(await _api.getJson('/api/admin/falcon-repair-route-scopes') as Map<String, dynamic>);
}
