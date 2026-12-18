import '../../core/network/api_client.dart';
import '../../domain/entities/cve_remediation.dart';
import '../../domain/repositories/repositories.dart';
import '../models/cve_remediation_mapper.dart';

class CveRemediationRepositoryImpl implements CveRemediationRepository {
  const CveRemediationRepositoryImpl(this._api);

  final ApiClient _api;

  // The id is in the path: encoded, though the server accepts only CVE-YYYY-NNNN and answers 400 to anything else.
  static String _path(String cveId, String tail) =>
      '/api/admin/vulnerabilities/${Uri.encodeComponent(cveId)}/$tail';

  @override
  Future<CveRemediation> read(String cveId) async =>
      cveRemediationFromJson(await _api.getJson(_path(cveId, 'remediation')) as Map<String, dynamic>);

  @override
  Future<int> patchNow(String cveId) async => cvePatchNowRaisedFromJson(await _api.postJson(_path(cveId, 'patch-now')));
}
