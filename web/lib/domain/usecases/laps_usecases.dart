import '../entities/laps.dart';
import '../repositories/repositories.dart';

class GetLapsSettings {
  const GetLapsSettings(this._repository);

  final LapsRepository _repository;

  Future<LapsSettings> call() => _repository.readSettings();
}

class UpdateLapsSettings {
  const UpdateLapsSettings(this._repository);

  final LapsRepository _repository;

  Future<LapsSettings> call(LapsSettings settings) => _repository.updateSettings(settings);
}

/// The LAPS screen's rows: every host that has reported.
class GetLocalAdminFleet {
  const GetLocalAdminFleet(this._repository);

  final LapsRepository _repository;

  Future<List<HostLocalAdmin>> call() => _repository.fleet();
}

/// One host's card: null until the host has reported.
class GetHostLocalAdmin {
  const GetHostLocalAdmin(this._repository);

  final LapsRepository _repository;

  Future<HostLocalAdmin?> call(String hostId) => _repository.forHost(hostId);
}

class RotateLocalAdminNow {
  const RotateLocalAdminNow(this._repository);

  final LapsRepository _repository;

  Future<void> call(String hostId) => _repository.rotateNow(hostId);
}

/// The lookup by serial number or hostname, removed hosts included.
class FindLocalAdminPasswords {
  const FindLocalAdminPasswords(this._repository);

  final LapsRepository _repository;

  Future<List<LocalAdminPassword>> call(String search) => _repository.find(search);
}

/// Reads one escrowed password, recorded on the server with the administrator's name and [reason], and announced in chat.
class RevealLocalAdminPassword {
  const RevealLocalAdminPassword(this._repository);

  final LapsRepository _repository;

  Future<RevealedLocalAdminPassword> call(String passwordId, String reason) => _repository.reveal(passwordId, reason);
}
