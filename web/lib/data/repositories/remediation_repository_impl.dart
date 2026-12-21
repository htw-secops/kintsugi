import '../../core/network/api_client.dart';
import '../../domain/entities/remediation.dart';
import '../../domain/repositories/repositories.dart';
import '../models/remediation_mapper.dart';

/// Talks to `/api/admin/remediation`.
class RemediationRepositoryImpl implements RemediationRepository {
  const RemediationRepositoryImpl(this._api);

  final ApiClient _api;

  static const _base = '/api/admin/remediation';

  @override
  Future<RemediationBoard> read() async => remediationFromJson(await _api.getJson(_base) as Map<String, dynamic>);

  @override
  Future<RemediationBoard> check() async => remediationFromJson(await _api.postJson('$_base/check') as Map<String, dynamic>);

  @override
  Future<void> setStatus(RemediationTask task, String action) async {
    await _api.postJson('$_base/status', body: {'key': task.key, 'title': task.title, 'kind': task.kind, 'action': action});
  }
}
