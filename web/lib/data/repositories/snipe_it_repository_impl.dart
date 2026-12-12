import '../../core/network/api_client.dart';
import '../../domain/entities/snipe_it.dart';
import '../../domain/repositories/snipe_it_repository.dart';
import '../models/snipe_it_mapper.dart';

/// Talks to `/api/admin/snipe-it-settings` (`AdminSnipeItSettingsController`).
class SnipeItSettingsRepositoryImpl implements SnipeItSettingsRepository {
  const SnipeItSettingsRepositoryImpl(this._api);

  final ApiClient _api;

  static const _path = '/api/admin/snipe-it-settings';

  @override
  Future<SnipeItSettings> read() async => snipeItSettingsFromJson(await _api.getJson(_path) as Map<String, dynamic>);

  @override
  Future<SnipeItSettings> update(SnipeItSettingsUpdate update) async => snipeItSettingsFromJson(
      await _api.putJson(_path, body: snipeItSettingsUpdateToJson(update)) as Map<String, dynamic>);

  @override
  Future<SnipeItOptions> options() async =>
      snipeItOptionsFromJson(await _api.getJson('$_path/options') as Map<String, dynamic>);

  @override
  Future<SnipeItSettings> allowNextRun() async =>
      snipeItSettingsFromJson(await _api.postJson('$_path/allow-next-run') as Map<String, dynamic>);

  @override
  Future<SnipeItSyncStatus> startSync() async =>
      snipeItSyncStatusFromJson(await _api.postJson('$_path/sync') as Map<String, dynamic>);

  @override
  Future<SnipeItSyncStatus> syncStatus() async =>
      snipeItSyncStatusFromJson(await _api.getJson('$_path/sync-status') as Map<String, dynamic>);

  @override
  Future<SnipeItOfficeNetworkPaste> parseOfficeNetworks(String text) async => snipeItOfficeNetworkPasteFromJson(
      await _api.postJson('$_path/office-networks/parse', body: {'text': text}) as Map<String, dynamic>);
}
