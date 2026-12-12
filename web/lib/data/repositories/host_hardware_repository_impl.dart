import '../../core/network/api_client.dart';
import '../../domain/entities/hardware_inventory.dart';
import '../../domain/repositories/repositories.dart';
import '../models/hardware_inventory_mapper.dart';

class HostHardwareRepositoryImpl implements HostHardwareRepository {
  const HostHardwareRepositoryImpl(this._api);

  final ApiClient _api;

  /// The single-host read, plural `/api/hosts/{id}` as `HostRepositoryImpl` explains: it is the only read that carries
  /// the inventory, which the list leaves out to stay light.
  @override
  Future<HostHardware> forHost(String hostId) async =>
      hostHardwareFromJson(await _api.getJson('/api/hosts/${Uri.encodeComponent(hostId)}') as Map<String, dynamic>);
}
