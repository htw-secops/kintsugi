import '../../core/network/api_client.dart';
import '../../core/network/json_reader.dart';
import '../../domain/entities/falcon_settings.dart';
import '../../domain/repositories/repositories.dart';

class FalconSettingsRepositoryImpl implements FalconSettingsRepository {
  const FalconSettingsRepositoryImpl(this._api);

  final ApiClient _api;

  static const _path = '/api/admin/falcon-settings';

  @override
  Future<FalconSettings> read() async => _map(await _api.getJson(_path) as Map<String, dynamic>);

  @override
  Future<FalconSettings> update({
    required bool enabled,
    required String clientId,
    required String clientSecret,
    required bool clearClientSecret,
  }) async =>
      _map(await _api.putJson(_path, body: {
        'enabled': enabled,
        'clientId': clientId,
        // Left out when blank: the server reads that as "keep the stored one"; removing it is the flag beside it.
        if (clientSecret.isNotEmpty) 'clientSecret': clientSecret,
        'clearClientSecret': clearClientSecret,
      }) as Map<String, dynamic>);

  @override
  Future<FalconSettings> syncNow() async => _map(await _api.postJson('$_path/sync') as Map<String, dynamic>);

  FalconSettings _map(Map<String, dynamic> json) => FalconSettings(
        enabled: json['enabled'] as bool? ?? false,
        clientId: json['clientId'] as String?,
        hasClientSecret: json['hasClientSecret'] as bool? ?? false,
        isConfigured: json['isConfigured'] as bool? ?? false,
        lastSyncUtc: dateTimeFromJson(json['lastSyncUtc']),
        lastSyncStatus: json['lastSyncStatus'] as String?,
        lastSyncFindings: (json['lastSyncFindings'] as num?)?.toInt(),
        lastError: json['lastError'] as String?,
      );
}
