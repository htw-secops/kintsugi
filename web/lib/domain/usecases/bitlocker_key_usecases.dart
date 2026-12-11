import '../entities/bitlocker_key.dart';
import '../repositories/repositories.dart';

/// One host's escrowed BitLocker keys, current and superseded: the host page's panel.
class GetHostBitLockerKeys {
  const GetHostBitLockerKeys(this._repository);

  final BitLockerKeyRepository _repository;

  Future<List<BitLockerKey>> call(String hostId) => _repository.forHost(hostId);
}

/// The lookup by key ID, serial number or hostname, removed hosts included.
class FindBitLockerKeys {
  const FindBitLockerKeys(this._repository);

  final BitLockerKeyRepository _repository;

  Future<List<BitLockerKey>> call(String search) => _repository.find(search);
}

/// Reads one recovery password, recorded on the server with the administrator's name and [reason].
class RevealBitLockerKey {
  const RevealBitLockerKey(this._repository);

  final BitLockerKeyRepository _repository;

  Future<RevealedBitLockerKey> call(String id, String reason) => _repository.reveal(id, reason);
}
