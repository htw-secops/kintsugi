import '../../core/network/api_client.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/host.dart';
import '../../domain/repositories/repositories.dart';

/// `AdminServerPatchingController` (IP-1130). Under `/api/admin/`, so nginx never asks this browser for an agent certificate.
class ServerPatchingRepositoryImpl implements ServerPatchingRepository {
  const ServerPatchingRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<void> setMode(String hostId, ServerPatchMode mode, {ServerPatchWindow? window}) async {
    await _api.putJson('/api/admin/server-patching/${Uri.encodeComponent(hostId)}/mode', body: serverPatchModeToJson(mode, window));
  }

  @override
  Future<void> requestRun(String hostId) async {
    await _api.postJson('/api/admin/server-patching/${Uri.encodeComponent(hostId)}/do-now');
  }
}

/// The body of `PUT .../mode`, mirroring `AdminServerPatchingController.ModeBody`: the mode by name, and the window
/// (`ServerPatchWindowDto`, day by name) only for Window mode.
Map<String, Object?> serverPatchModeToJson(ServerPatchMode mode, ServerPatchWindow? window) => {
      'mode': mode.wireName,
      if (mode == ServerPatchMode.window && window != null)
        'window': {
          'day': window.dayName,
          'start': window.start,
          'hours': window.hours,
          'timeZone': window.timeZone,
        },
    };
