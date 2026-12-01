import '../../core/network/api_client.dart';
import '../../domain/entities/windows_repair_media.dart';
import '../../domain/repositories/repositories.dart';
import '../models/windows_repair_media_mapper.dart';

class WindowsRepairMediaRepositoryImpl implements WindowsRepairMediaRepository {
  const WindowsRepairMediaRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<WindowsRepairMediaStatus> status() async => windowsRepairMediaStatusFromJson(
        await _api.getJson('/api/admin/windows-media') as Map<String, dynamic>,
      );

  @override
  Future<WindowsRepairMediaJob> request({
    required String downloadUrl,
    required String sha256,
    required int build,
    required String language,
  }) async =>
      windowsRepairMediaJobFromJson(
        await _api.postJson('/api/admin/windows-media', body: {
          'downloadUrl': downloadUrl,
          'sha256': sha256,
          'build': build,
          'language': language,
        }) as Map<String, dynamic>,
      );
}
