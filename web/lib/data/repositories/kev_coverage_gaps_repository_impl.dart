import '../../core/network/api_client.dart';
import '../../domain/entities/kev_coverage_gaps.dart';
import '../../domain/repositories/repositories.dart';
import '../models/kev_coverage_gaps_mapper.dart';

class KevCoverageGapsRepositoryImpl implements KevCoverageGapsRepository {
  const KevCoverageGapsRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<KevCoverageGaps> read() async =>
      kevCoverageGapsFromJson(await _api.getJson('/api/admin/vulnerabilities/kev-coverage-gaps'));
}
