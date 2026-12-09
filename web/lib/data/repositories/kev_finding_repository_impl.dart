import '../../core/network/api_client.dart';
import '../../domain/entities/kev_findings.dart';
import '../../domain/repositories/repositories.dart';
import '../models/kev_findings_mapper.dart';

class KevFindingRepositoryImpl implements KevFindingRepository {
  const KevFindingRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<HostKevFindings> forHost(String hostId) async => hostKevFindingsFromJson(
        await _api.getJson('/api/hosts/${Uri.encodeComponent(hostId)}/kev-findings') as Map<String, dynamic>,
      );

  @override
  Future<FalconSummary> summary() async =>
      falconSummaryFromJson(await _api.getJson('/api/admin/falcon-settings/summary') as Map<String, dynamic>);
}
