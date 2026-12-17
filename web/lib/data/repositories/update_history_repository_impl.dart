import '../../core/network/api_client.dart';
import '../../domain/entities/update_history.dart';
import '../../domain/repositories/repositories.dart';
import '../models/update_history_mapper.dart';

/// Talks to `/api/admin/update-history`.
class UpdateHistoryRepositoryImpl implements UpdateHistoryRepository {
  const UpdateHistoryRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<UpdateHistory> get(String hostId) async {
    final json = await _api.getJson('/api/admin/update-history/${Uri.encodeComponent(hostId)}');
    return updateHistoryFromJson(json as Map<String, dynamic>);
  }
}
