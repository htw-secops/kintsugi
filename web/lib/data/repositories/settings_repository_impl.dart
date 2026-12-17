import '../../core/network/api_client.dart';
import '../../core/platform/page_navigator.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/settings.dart';
import '../../domain/repositories/repositories.dart';
import '../models/restart_policy_mapper.dart';
import '../models/settings_mapper.dart';

/// The AI agent's settings, which are the one set that already had a REST surface of its own —
/// `/api/ai-settings`, gated at the class level — so this points at that rather than at
/// `/api/admin/settings`.
class AiAgentSettingsRepositoryImpl implements AiAgentSettingsRepository {
  const AiAgentSettingsRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<AiAgentSettings> read() async =>
      aiAgentSettingsFromJson(await _api.getJson('/api/ai-settings') as Map<String, dynamic>);

  @override
  Future<AiAgentSettings> update(AiAgentSettingsUpdate update) async => aiAgentSettingsFromJson(
        await _api.putJson('/api/ai-settings', body: {
          // An ordinal, not a name: AiProvider carries no JSON converter, so System.Text.Json
          // reads it as a number. See lib/core/network/json_reader.dart for why that asymmetry is
          // not ours to tidy up.
          'provider': update.provider.index,
          'apiKey': update.apiKey,
          'baseUrl': update.baseUrl,
          'model': update.model,
          'isEnabled': update.isEnabled,
        }) as Map<String, dynamic>,
      );

  @override
  Future<List<String>> ollamaModels(String baseUrl) async {
    final json = await _api.getJson('/api/ai-settings/ollama-models', query: {'baseUrl': baseUrl});
    return json is List ? json.map((e) => e.toString()).toList() : const [];
  }

  @override
  Future<GooseCliStatus> gooseCliStatus(String? endpoint) async => gooseCliStatusFromJson(
        await _api.getJson('/api/ai-settings/goose-cli-status', query: {'endpoint': endpoint})
            as Map<String, dynamic>,
      );

  @override
  Future<ClaudeAgentSdkStatus> claudeAgentSdkStatus() async => claudeAgentSdkStatusFromJson(
        await _api.getJson('/api/ai-settings/claude-agent-sdk-status') as Map<String, dynamic>,
      );
}

class AuthenticationSettingsRepositoryImpl implements AuthenticationSettingsRepository {
  const AuthenticationSettingsRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<AuthenticationSettings> read() async => authenticationSettingsFromJson(
        await _api.getJson('/api/admin/settings/authentication') as Map<String, dynamic>,
      );

  @override
  Future<AuthenticationSettings> update({
    required AuthProvider provider,
    required String? clientId,
    required String? clientSecret,
    required String? authority,
    required String? tenantId,
    required String? hostedDomain,
    required bool isEnabled,
    required List<String>? adminEmails,
  }) async =>
      authenticationSettingsFromJson(
        await _api.putJson('/api/admin/settings/authentication', body: {
          'provider': provider.index,
          'clientId': clientId,
          'clientSecret': clientSecret,
          'authority': authority,
          'tenantId': tenantId,
          'hostedDomain': hostedDomain,
          'isEnabled': isEnabled,
          'adminEmails': adminEmails,
        }) as Map<String, dynamic>,
      );
}

class AdministratorsRepositoryImpl implements AdministratorsRepository {
  const AdministratorsRepositoryImpl(this._api);

  final ApiClient _api;

  static const _path = '/api/admin/settings/administrators';

  @override
  Future<List<Administrator>> list() async => administratorsFromJson(await _api.getJson(_path));

  @override
  Future<List<Administrator>> add(List<String> emails) async =>
      administratorsFromJson(await _api.postJson(_path, body: {'emails': emails}));

  @override
  Future<List<Administrator>> remove(String email) async =>
      administratorsFromJson(await _api.deleteJson(_path, query: {'email': email}));
}

class AuditSettingsRepositoryImpl implements AuditSettingsRepository {
  const AuditSettingsRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<AuditSettings> read() async => auditSettingsFromJson(
        await _api.getJson('/api/admin/settings/auditing') as Map<String, dynamic>,
      );

  @override
  Future<AuditSettings> update({
    required AuditProvider provider,
    required bool isEnabled,
    required String? endpoint,
    required String? region,
    required String? clientId,
    required String? secret,
    required bool clearSecret,
    required String? tenantId,
    required String? projectId,
    required String? logGroup,
    required String? dataCollectionRuleId,
    required String? stream,
    required String? index,
  }) async =>
      auditSettingsFromJson(
        await _api.putJson('/api/admin/settings/auditing', body: {
          'provider': provider.index,
          'isEnabled': isEnabled,
          'endpoint': endpoint,
          'region': region,
          'clientId': clientId,
          'secret': secret,
          'clearSecret': clearSecret,
          'tenantId': tenantId,
          'projectId': projectId,
          'logGroup': logGroup,
          'dataCollectionRuleId': dataCollectionRuleId,
          'stream': stream,
          'index': index,
        }) as Map<String, dynamic>,
      );
}

class GitHubSettingsRepositoryImpl implements GitHubSettingsRepository {
  const GitHubSettingsRepositoryImpl(this._api, this._navigator);

  final ApiClient _api;
  final PageNavigator _navigator;

  @override
  Future<GitHubSettings> read() async => gitHubSettingsFromJson(
        await _api.getJson('/api/admin/settings/github') as Map<String, dynamic>,
      );

  @override
  Future<GitHubSettings> update({
    required String? agentPackageRepository,
    required String? scriptApprovalRepository,
    required String? apiToken,
    required bool clearApiToken,
    required String? scriptApprovalToken,
    required bool clearScriptApprovalToken,
  }) async =>
      gitHubSettingsFromJson(
        await _api.putJson('/api/admin/settings/github', body: {
          'agentPackageRepository': agentPackageRepository,
          'scriptApprovalRepository': scriptApprovalRepository,
          'apiToken': apiToken,
          'clearApiToken': clearApiToken,
          'scriptApprovalToken': scriptApprovalToken,
          'clearScriptApprovalToken': clearScriptApprovalToken,
        }) as Map<String, dynamic>,
      );

  @override
  Future<void> startGitHubAppSetup({required String? organization, required String? name}) async {
    final manifest = gitHubAppManifestFromJson(
      await _api.getJson('/api/admin/settings/github/app/manifest', query: {
        'organization': organization == null || organization.isEmpty ? null : organization,
        'name': name == null || name.isEmpty ? null : name,
      }) as Map<String, dynamic>,
    );

    // A form POST from the page, not a request: GitHub answers with its own confirmation page, and
    // the browser has to be the thing that lands on it — the same reason sign-out is a form.
    _navigator.post(manifest.createUrl, fields: {'manifest': manifest.manifest});
  }

  @override
  Future<GitHubSettings> disconnectGitHubApp() async => gitHubSettingsFromJson(
        await _api.deleteJson('/api/admin/settings/github/app') as Map<String, dynamic>,
      );
}

class VantaSettingsRepositoryImpl implements VantaSettingsRepository {
  const VantaSettingsRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<VantaSettings> read() async => vantaSettingsFromJson(
        await _api.getJson('/api/admin/settings/vanta') as Map<String, dynamic>,
      );

  @override
  Future<VantaSettings> update({
    required bool enabled,
    required String? clientId,
    required String? clientSecret,
    required bool clearClientSecret,
    required String? apiBaseUrl,
    required String? vulnerableComponentResourceId,
    required String? packageVulnerabilityResourceId,
    required String? consoleBaseUrl,
    required double? severity,
    required int? syncIntervalHours,
  }) async =>
      vantaSettingsFromJson(
        await _api.putJson('/api/admin/settings/vanta', body: {
          'enabled': enabled,
          'clientId': clientId,
          'clientSecret': clientSecret,
          'clearClientSecret': clearClientSecret,
          'apiBaseUrl': apiBaseUrl,
          'vulnerableComponentResourceId': vulnerableComponentResourceId,
          'packageVulnerabilityResourceId': packageVulnerabilityResourceId,
          'consoleBaseUrl': consoleBaseUrl,
          'severity': severity,
          'syncIntervalHours': syncIntervalHours,
        }) as Map<String, dynamic>,
      );

  @override
  Future<VantaSyncStatus> readSyncStatus() async => vantaSyncStatusFromJson(
        await _api.getJson('/api/admin/settings/vanta/sync-status') as Map<String, dynamic>,
      );

  @override
  Future<VantaSyncStatus> startSync() async => vantaSyncStatusFromJson(
        await _api.postJson('/api/admin/settings/vanta/sync') as Map<String, dynamic>,
      );
}

class FalconSettingsRepositoryImpl implements FalconSettingsRepository {
  const FalconSettingsRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<FalconSettings> read() async =>
      falconSettingsFromJson(await _api.getJson('/api/admin/falcon-settings') as Map<String, dynamic>);

  @override
  Future<FalconSettings> update({
    required bool enabled,
    required String? clientId,
    required String? clientSecret,
    required bool clearClientSecret,
    required String? apiBaseUrl,
    required int? graceHours,
    required List<String>? browserUpdateApps,
  }) async =>
      falconSettingsFromJson(
        await _api.putJson('/api/admin/falcon-settings', body: {
          'enabled': enabled,
          'clientId': clientId,
          'clientSecret': clientSecret,
          'clearClientSecret': clearClientSecret,
          'apiBaseUrl': apiBaseUrl,
          'graceHours': graceHours,
          'browserUpdateApps': browserUpdateApps,
        }) as Map<String, dynamic>,
      );
}

class DeviceInvestigationSettingsRepositoryImpl implements DeviceInvestigationSettingsRepository {
  const DeviceInvestigationSettingsRepositoryImpl(this._api);

  final ApiClient _api;

  static const _path = '/api/admin/settings/device-investigation';

  @override
  Future<DeviceInvestigationSettings> read() async =>
      deviceInvestigationSettingsFromJson(await _api.getJson(_path) as Map<String, dynamic>);

  @override
  Future<DeviceInvestigationSettings> update({
    required bool enabled,
    required String? slackWebhookUrl,
    required String? consoleBaseUrl,
    required bool clearSlackWebhook,
    required bool scheduleMemoryTest,
    required bool installDeviceUpdates,
    bool repairSystemFiles = true,
    bool reinstallWindows = true,
    bool installMakerBios = false,
    String? cveAlertWebhookUrl,
    bool clearCveAlertWebhook = false,
  }) async =>
      deviceInvestigationSettingsFromJson(
        await _api.putJson(_path, body: {
          'enabled': enabled,
          'slackWebhookUrl': slackWebhookUrl,
          'consoleBaseUrl': consoleBaseUrl,
          'clearSlackWebhook': clearSlackWebhook,
          'scheduleMemoryTest': scheduleMemoryTest,
          'installDeviceUpdates': installDeviceUpdates,
          'repairSystemFiles': repairSystemFiles,
          'reinstallWindows': reinstallWindows,
          'installMakerBios': installMakerBios,
          'cveAlertWebhookUrl': cveAlertWebhookUrl,
          'clearCveAlertWebhook': clearCveAlertWebhook,
        }) as Map<String, dynamic>,
      );

  @override
  Future<void> sendTestAlert({bool cve = false}) => _api.postJson(cve ? '$_path/test-cve-alert' : '$_path/test');
}

/// Talks to `/api/admin/outlook-signature-source` (`AdminOutlookSignatureSourceController`). Not under
/// `/settings/` like the others, because that is where the server put it; both are `/api/admin/`.
class OutlookSignatureSourceRepositoryImpl implements OutlookSignatureSourceRepository {
  const OutlookSignatureSourceRepositoryImpl(this._api);

  final ApiClient _api;

  static const _path = '/api/admin/outlook-signature-source';

  @override
  Future<OutlookSignatureSource> read() async =>
      outlookSignatureSourceFromJson(await _api.getJson(_path) as Map<String, dynamic>);

  /// The body is `UpdateOutlookSignatureSourceCommand`; the pull-status fields are the pull's to write.
  @override
  Future<OutlookSignatureSource> update({
    required bool enabled,
    required String? endpointUrl,
    required String? windowsUsernameSuffix,
  }) async =>
      outlookSignatureSourceFromJson(
        await _api.putJson(_path, body: {
          'enabled': enabled,
          'endpointUrl': endpointUrl,
          'windowsUsernameSuffix': windowsUsernameSuffix,
        }) as Map<String, dynamic>,
      );
}

/// Talks to `/api/admin/asset-register`. The PUT body is the settings alone; the pull-status fields are
/// the pull's to write.
class AssetRegisterRepositoryImpl implements AssetRegisterRepository {
  const AssetRegisterRepositoryImpl(this._api);

  final ApiClient _api;

  static const _path = '/api/admin/asset-register';

  @override
  Future<AssetRegisterSettings> read() async =>
      assetRegisterSettingsFromJson(await _api.getJson(_path) as Map<String, dynamic>);

  @override
  Future<AssetRegisterSettings> update({
    required bool enabled,
    required String? endpointUrl,
    required String? healthAudience,
    required List<String> healthCallers,
    required List<String> horizonCallers,
    required List<String> kevCallers,
    required List<String> removalCallers,
  }) async =>
      assetRegisterSettingsFromJson(
        await _api.putJson(_path, body: {
          'enabled': enabled,
          'endpointUrl': endpointUrl,
          'healthAudience': healthAudience,
          'healthCallers': healthCallers,
          'horizonCallers': horizonCallers,
          'kevCallers': kevCallers,
          'removalCallers': removalCallers,
        }) as Map<String, dynamic>,
      );

  @override
  Future<AssetRegisterPullResult?> pull() async => assetRegisterPullResultFromJson(await _api.postJson('$_path/pull'));
}

/// Talks to `/api/admin/warranty-settings`.
class WarrantySettingsRepositoryImpl implements WarrantySettingsRepository {
  const WarrantySettingsRepositoryImpl(this._api);

  final ApiClient _api;

  static const _path = '/api/admin/warranty-settings';

  @override
  Future<WarrantySettings> read() async =>
      warrantySettingsFromJson(await _api.getJson(_path) as Map<String, dynamic>);

  @override
  Future<WarrantySettings> update(WarrantySettingsUpdate update) async => warrantySettingsFromJson(
        await _api.putJson(_path, body: {
          'enabled': update.enabled,
          'hpClientId': update.hpClientId,
          'hpClientSecret': update.hpClientSecret,
          'surfaceTenantId': update.surfaceTenantId,
          'surfaceClientId': update.surfaceClientId,
          'surfaceClientSecret': update.surfaceClientSecret,
          'surfaceSubscriptionKey': update.surfaceSubscriptionKey,
        }) as Map<String, dynamic>,
      );
}

class PatchingPolicySettingsRepositoryImpl implements PatchingPolicySettingsRepository {
  const PatchingPolicySettingsRepositoryImpl(this._api);

  final ApiClient _api;

  /// Reads from `/api/admin/settings/patching-policy`, not the `/api/patching-policy` the agents
  /// poll. Same data; that path is inside nginx's agent regex and needs a client certificate.
  @override
  Future<PatchingPolicySettings> read() async => patchingPolicyFromJson(
        await _api.getJson('/api/admin/settings/patching-policy') as Map<String, dynamic>,
      );

  @override
  Future<PatchingPolicySettings> update(PatchingPolicySettings settings) async =>
      patchingPolicyFromJson(
        await _api.putJson('/api/admin/settings/patching-policy', body: patchingPolicyToJson(settings))
            as Map<String, dynamic>,
      );
}

class RestartPolicySettingsRepositoryImpl implements RestartPolicySettingsRepository {
  const RestartPolicySettingsRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<RestartPolicySettings> read() async =>
      restartPolicyFromJson(await _api.getJson('/api/admin/settings/restart-policy') as Map<String, dynamic>);

  @override
  Future<RestartPolicySettings> update(RestartPolicySettings settings) async => restartPolicyFromJson(
        await _api.putJson('/api/admin/settings/restart-policy', body: restartPolicyToJson(settings))
            as Map<String, dynamic>,
      );
}

class AiRoutingRepositoryImpl implements AiRoutingRepository {
  const AiRoutingRepositoryImpl(this._api);

  final ApiClient _api;

  static const _base = '/api/ai-settings';

  @override
  Future<AiRouting> read() async =>
      aiRoutingFromJson(await _api.getJson('$_base/routing') as Map<String, dynamic>);

  @override
  Future<AiCatalog> catalog({bool refresh = false}) async => aiCatalogFromJson(
        await _api.getJson('$_base/catalog', query: {'refresh': refresh ? 'true' : null}) as Map<String, dynamic>,
      );

  @override
  Future<AiConnection> saveConnection(AiConnectionDraft draft) async {
    // Enums go as ordinals: the server has no string-enum converter for these (see json_reader).
    final body = {
      'name': draft.name,
      'catalogProviderId': draft.catalogProviderId,
      'protocol': draft.protocol.index,
      'baseUrl': draft.baseUrl,
      'authMode': draft.authMode.index,
      'apiKey': draft.apiKey,
      'googleCloudProject': draft.googleCloudProject,
      'googleCloudLocation': draft.googleCloudLocation,
      'useHostedWebSearch': draft.useHostedWebSearch,
    };
    final json = draft.id == null
        ? await _api.postJson('$_base/connections', body: body)
        : await _api.putJson('$_base/connections/${draft.id}', body: body);
    return aiConnectionFromJson(json as Map<String, dynamic>);
  }

  @override
  Future<void> deleteConnection(String id) => _api.delete('$_base/connections/$id');

  @override
  Future<AiConnectionTestResult> testConnection(String id, String model) async => aiConnectionTestResultFromJson(
        await _api.postJson('$_base/connections/$id/test?model=${Uri.encodeQueryComponent(model)}')
            as Map<String, dynamic>,
      );

  @override
  Future<AiFeatureRoute> setRoute(AiFeature feature, String connectionId, String model) async =>
      aiFeatureRouteFromJson(await _api.putJson('$_base/routes/${feature.wireName}',
          body: {'connectionId': connectionId, 'model': model}) as Map<String, dynamic>);

  @override
  Future<void> clearRoute(AiFeature feature) => _api.delete('$_base/routes/${feature.wireName}');

  @override
  Future<AiAgentSettings> updateWebSearch(
          {required WebSearchBackend backend,
          required String? apiKey,
          required bool clearApiKey,
          required String? baseUrl}) async =>
      aiAgentSettingsFromJson(await _api.putJson('$_base/web-search', body: {
        'backend': backend.index,
        'apiKey': apiKey,
        'clearApiKey': clearApiKey,
        'baseUrl': baseUrl,
      }) as Map<String, dynamic>);
}
