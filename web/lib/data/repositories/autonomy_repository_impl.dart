import '../../core/network/api_client.dart';
import '../../domain/entities/autonomy.dart';
import '../../domain/entities/fleet_coverage.dart';
import '../../domain/repositories/repositories.dart';
import '../models/autonomy_mapper.dart';

/// Talks to `/api/admin/autonomy`.
class AutonomyRepositoryImpl implements AutonomyRepository {
  const AutonomyRepositoryImpl(this._api);

  final ApiClient _api;

  static const _base = '/api/admin/autonomy';

  @override
  Future<Autonomy> get(AutonomyPeriod period, {String? month}) async {
    final json = await _api.getJson(
      _base,
      query: {'period': period.wire, if (period == AutonomyPeriod.month && month != null) 'month': month},
    );
    return autonomyFromJson(json as Map<String, dynamic>);
  }

  @override
  Future<FleetCoverage> coverage() async =>
      fleetCoverageFromJson(await _api.getJson('$_base/coverage') as Map<String, dynamic>);

  @override
  Future<AutonomyDevicesPage> devices(String key, {int skip = 0, int take = 25, String? search}) async {
    final json = await _api.getJson(
      '$_base/causes/${Uri.encodeComponent(key)}/devices',
      query: {'skip': '$skip', 'take': '$take', if (search != null && search.isNotEmpty) 'search': search},
    );
    return autonomyDevicesPageFromJson(json as Map<String, dynamic>);
  }

  @override
  Future<KevBacklog> kevBacklog({int days = 60}) async {
    final json = await _api.getJson('$_base/v2/kev-backlog', query: {'days': '$days'});
    return kevBacklogFromJson(json as Map<String, dynamic>);
  }

  @override
  Future<MostExposedDevices> mostExposedDevices({int take = 5}) async {
    final json = await _api.getJson('$_base/v2/most-exposed-devices', query: {'take': '$take'}) as Map<String, dynamic>;
    return exposedDevicesFromJson(json);
  }

  @override
  Future<EndOfLifeReport> endOfLifeReport() async =>
      endOfLifeReportFromJson(await _api.getJson('$_base/end-of-life-report') as Map<String, dynamic>);

  @override
  Future<ExposureReport> exposureReport() async =>
      exposureReportFromJson(await _api.getJson('$_base/v2/exposure-report') as Map<String, dynamic>);

  static const _treatments = '/api/admin/vulnerabilities/cve-treatments';

  @override
  Future<void> setCveTreatment(String cveId, {required String owner, DateTime? targetDate, String? interimControl}) async {
    await _api.putJson('$_treatments/${Uri.encodeComponent(cveId)}', body: {
      'owner': owner,
      'targetDate': targetDate == null ? null : '${targetDate.year.toString().padLeft(4, '0')}-${targetDate.month.toString().padLeft(2, '0')}-${targetDate.day.toString().padLeft(2, '0')}',
      'interimControl': interimControl,
    });
  }

  @override
  Future<void> clearCveTreatment(String cveId) => _api.delete('$_treatments/${Uri.encodeComponent(cveId)}');

  @override
  Future<WindowsUpdateStatus> windowsUpdates() async =>
      windowsUpdateStatusFromJson(await _api.getJson('$_base/windows-updates') as Map<String, dynamic>);

  @override
  Future<SystemUpdateStatus> systemUpdates(String system) async =>
      systemUpdateStatusFromJson(await _api.getJson('$_base/system-updates?system=$system') as Map<String, dynamic>);

  @override
  Future<AutonomyPatchNowResult> patchNow(String key, {required int expectedConnected, required bool includeOffline}) async {
    final json = await _api.postJson(
      '$_base/causes/${Uri.encodeComponent(key)}/patch-now',
      body: {'expectedConnected': expectedConnected, 'includeOffline': includeOffline},
    );
    return autonomyPatchNowResultFromJson(json as Map<String, dynamic>);
  }
}
