import '../../core/network/api_client.dart';
import '../../domain/entities/bitlocker_key.dart';
import '../../domain/repositories/repositories.dart';
import '../models/bitlocker_key_mapper.dart';

class BitLockerKeyRepositoryImpl implements BitLockerKeyRepository {
  BitLockerKeyRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<List<BitLockerKey>> forHost(String hostId) async =>
      bitLockerKeysFromJson(await _api.getJson('/api/admin/bitlocker-keys/host/${Uri.encodeComponent(hostId)}'));

  @override
  Future<List<BitLockerKey>> find(String search) async =>
      bitLockerKeysFromJson(await _api.getJson('/api/admin/bitlocker-keys', query: {'search': search}));

  /// A POST although it returns data: it writes the reveal's record, and a GET could be fired by a cross-site navigation.
  @override
  Future<RevealedBitLockerKey> reveal(String id, String reason) async => revealedBitLockerKeyFromJson(
        await _api.postJson('/api/admin/bitlocker-keys/${Uri.encodeComponent(id)}/reveal', body: {'reason': reason})
            as Map<String, dynamic>,
      );
}
