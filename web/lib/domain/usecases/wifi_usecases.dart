import '../entities/wifi_network.dart';
import '../repositories/repositories.dart';

/// Every network with its counts.
class GetWifiNetworks {
  const GetWifiNetworks(this._repository);

  final WifiRepository _repository;

  Future<List<WifiNetwork>> call() => _repository.read();
}

/// Adds a network (no id) or changes one. Saving is what signs it on the server.
class SaveWifiNetwork {
  const SaveWifiNetwork(this._repository);

  final WifiRepository _repository;

  Future<void> call(String? id, WifiNetworkDraft draft) => _repository.save(id, draft);
}

/// Deletes a network. Every device that has it forgets it at its next check-in.
class DeleteWifiNetwork {
  const DeleteWifiNetwork(this._repository);

  final WifiRepository _repository;

  Future<void> call(String id) => _repository.delete(id);
}

/// The devices one network is served to.
class GetWifiNetworkHosts {
  const GetWifiNetworkHosts(this._repository);

  final WifiRepository _repository;

  Future<List<WifiNetworkHost>> call(String networkId) => _repository.hosts(networkId);
}

/// The networks one device gets, for the host page.
class GetHostWifi {
  const GetHostWifi(this._repository);

  final WifiRepository _repository;

  Future<List<HostWifi>> call(String hostId) => _repository.forHost(hostId);
}
