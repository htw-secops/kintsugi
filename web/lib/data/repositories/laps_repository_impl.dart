import '../../core/network/api_client.dart';
import '../../domain/entities/laps.dart';
import '../../domain/repositories/repositories.dart';
import '../models/laps_mapper.dart';

class LapsRepositoryImpl implements LapsRepository {
  LapsRepositoryImpl(this._api);

  final ApiClient _api;

  static const _base = '/api/admin/local-admin';

  @override
  Future<LapsSettings> readSettings() async => lapsSettingsFromJson(await _api.getJson('$_base/settings') as Map<String, dynamic>);

  @override
  Future<LapsSettings> updateSettings(LapsSettings settings) async =>
      lapsSettingsFromJson(await _api.putJson('$_base/settings', body: lapsSettingsToJson(settings)) as Map<String, dynamic>);

  @override
  Future<List<HostLocalAdmin>> fleet() async => hostLocalAdminsFromJson(await _api.getJson(_base));

  @override
  Future<HostLocalAdmin?> forHost(String hostId) async {
    final json = await _api.getJson('$_base/host/${Uri.encodeComponent(hostId)}');
    return json is Map<String, dynamic> ? hostLocalAdminFromJson(json) : null;
  }

  @override
  Future<void> rotateNow(String hostId) async {
    await _api.postJson('$_base/${Uri.encodeComponent(hostId)}/rotate');
  }

  @override
  Future<List<LocalAdminPassword>> find(String search) async =>
      localAdminPasswordsFromJson(await _api.getJson('$_base/passwords', query: {'search': search}));

  /// A POST although it returns data: it writes the reveal's records, and a GET could be fired by a cross-site navigation.
  @override
  Future<RevealedLocalAdminPassword> reveal(String passwordId, String reason) async => revealedLocalAdminPasswordFromJson(
        await _api.postJson('$_base/passwords/${Uri.encodeComponent(passwordId)}/reveal', body: {'reason': reason}) as Map<String, dynamic>,
      );
}
