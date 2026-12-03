import '../../core/network/api_client.dart';
import '../../domain/entities/security_agent_install.dart';
import '../../domain/repositories/repositories.dart';
import '../models/security_agent_install_mapper.dart';

class SecurityAgentInstallRepositoryImpl
    implements SecurityAgentInstallRepository {
  const SecurityAgentInstallRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<List<SecurityAgentInstall>> forHost(String hostId) async =>
      ((await _api.getJson(
            '/api/hosts/${Uri.encodeComponent(hostId)}/security-agent-installs',
          )) as List<dynamic>)
          .map((e) => securityAgentInstallFromJson(e as Map<String, dynamic>))
          .toList();
}
