import '../../core/network/api_client.dart';
import '../../core/network/json_reader.dart';
import '../../domain/entities/wifi_network.dart';
import '../../domain/repositories/repositories.dart';
import '../models/wifi_network_mapper.dart';

/// Talks to `/api/admin/wifi-networks` (`AdminWifiNetworksController`, `[RequireAdminSession]`).
/// The list is a bare JSON array; a save answers with the one network, a delete with 204.
class WifiRepositoryImpl implements WifiRepository {
  const WifiRepositoryImpl(this._api);

  final ApiClient _api;

  static const _base = '/api/admin/wifi-networks';

  static String _network(String id) => '$_base/${Uri.encodeComponent(id)}';

  @override
  Future<List<WifiNetwork>> read() async => listFromJson(await _api.getJson(_base), wifiNetworkFromJson);

  @override
  Future<void> save(String? id, WifiNetworkDraft draft) async {
    if (id == null) {
      await _api.postJson(_base, body: draft.toJson());
    } else {
      await _api.putJson(_network(id), body: draft.toJson());
    }
  }

  @override
  Future<void> delete(String id) async {
    await _api.deleteJson(_network(id));
  }

  @override
  Future<List<WifiNetworkHost>> hosts(String networkId) async =>
      listFromJson(await _api.getJson('${_network(networkId)}/hosts'), wifiNetworkHostFromJson);

  @override
  Future<List<HostWifi>> forHost(String hostId) async =>
      listFromJson(await _api.getJson('$_base/hosts/${Uri.encodeComponent(hostId)}'), hostWifiFromJson);
}
