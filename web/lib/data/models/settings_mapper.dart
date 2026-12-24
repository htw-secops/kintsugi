import 'dart:convert';
import 'dart:typed_data';

import '../../core/network/json_reader.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/settings.dart';

const _aiProviderNames = ['Anthropic', 'OpenAI', 'Ollama', 'GooseCli', 'ClaudeAgentSdk', 'Routed'];
const _aiWireProtocolNames = ['OpenAiChatCompletions', 'OpenAiResponses', 'Anthropic', 'Google', 'Ollama'];
const _aiAuthModeNames = ['ApiKey', 'None', 'GoogleCloud'];
const _aiFeatureNames = ['ScriptResearch', 'ScriptRepair', 'CpeSuggestion', 'FailureClassification', 'DeviceInvestigation', 'ContainmentAdvice'];
const _webSearchBackendNames = ['None', 'OllamaWeb', 'Tavily', 'Brave', 'SearXng'];
const _authProviderNames = ['GoogleWorkspace', 'MicrosoftEntra', 'GenericOidc', 'Clerk'];
const _auditProviderNames = [
  'Datadog',
  'GrafanaLoki',
  'GoogleCloudLogging',
  'AwsCloudWatch',
  'AzureMonitor',
  'SplunkHec',
  'GenericHttp',
];
const _timeUnitNames = ['Hours', 'Days'];

/// Reads an `AiAgentSettingsDto`.
AiAgentSettings aiAgentSettingsFromJson(Map<String, dynamic> json) => AiAgentSettings(
      provider: enumFromJson(json['provider'], AiProvider.values, _aiProviderNames, AiProvider.anthropic),
      model: json['model'] as String?,
      baseUrl: json['baseUrl'] as String?,
      isEnabled: json['isEnabled'] as bool? ?? false,
      hasApiKey: json['hasApiKey'] as bool? ?? false,
      webSearchBackend: enumFromJson(
          json['webSearchBackend'], WebSearchBackend.values, _webSearchBackendNames, WebSearchBackend.none),
      hasWebSearchApiKey: json['hasWebSearchApiKey'] as bool? ?? false,
      webSearchBaseUrl: json['webSearchBaseUrl'] as String?,
    );

AiWireProtocol _protocol(Object? raw) =>
    enumFromJson(raw, AiWireProtocol.values, _aiWireProtocolNames, AiWireProtocol.openAiChatCompletions);

/// Reads an `AiConnectionDto`.
AiConnection aiConnectionFromJson(Map<String, dynamic> json) => AiConnection(
      id: json['id'] as String? ?? '',
      name: json['name'] as String? ?? '',
      catalogProviderId: json['catalogProviderId'] as String?,
      protocol: _protocol(json['protocol']),
      baseUrl: json['baseUrl'] as String?,
      authMode: enumFromJson(json['authMode'], AiAuthMode.values, _aiAuthModeNames, AiAuthMode.apiKey),
      hasApiKey: json['hasApiKey'] as bool? ?? false,
      googleCloudProject: json['googleCloudProject'] as String?,
      googleCloudLocation: json['googleCloudLocation'] as String?,
      useHostedWebSearch: json['useHostedWebSearch'] as bool? ?? false,
    );

/// Reads an `AiFeatureRouteDto`.
AiFeatureRoute aiFeatureRouteFromJson(Map<String, dynamic> json) => AiFeatureRoute(
      feature: enumFromJson(json['feature'], AiFeature.values, _aiFeatureNames, AiFeature.scriptResearch),
      connectionId: json['connectionId'] as String? ?? '',
      model: json['model'] as String? ?? '',
    );

/// Reads an `AiRoutingDto`.
AiRouting aiRoutingFromJson(Map<String, dynamic> json) => AiRouting(
      connections: [
        for (final c in json['connections'] as List<dynamic>? ?? const []) aiConnectionFromJson(c as Map<String, dynamic>),
      ],
      routes: [
        for (final r in json['routes'] as List<dynamic>? ?? const []) aiFeatureRouteFromJson(r as Map<String, dynamic>),
      ],
    );

/// Reads an `AiCatalogDto`.
AiCatalog aiCatalogFromJson(Map<String, dynamic> json) => AiCatalog(
      fetchedAt: dateTimeFromJson(json['fetchedAtUtc']),
      isStale: json['isStale'] as bool? ?? false,
      providers: [
        for (final p in json['providers'] as List<dynamic>? ?? const [])
          AiCatalogProvider(
            id: (p as Map<String, dynamic>)['id'] as String? ?? '',
            name: p['name'] as String? ?? '',
            protocol: _protocol(p['protocol']),
            defaultBaseUrl: p['defaultBaseUrl'] as String?,
            requiresApiKey: p['requiresApiKey'] as bool? ?? false,
            usesGoogleCloud: p['usesGoogleCloud'] as bool? ?? false,
            docUrl: p['docUrl'] as String?,
            models: [
              for (final m in p['models'] as List<dynamic>? ?? const [])
                AiCatalogModel(
                  id: (m as Map<String, dynamic>)['id'] as String? ?? '',
                  name: m['name'] as String? ?? '',
                  protocol: _protocol(m['protocol']),
                  toolCall: m['toolCall'] as bool? ?? false,
                  reasoning: m['reasoning'] as bool? ?? false,
                  contextLimit: (m['contextLimit'] as num?)?.toInt(),
                ),
            ],
          ),
      ],
    );

/// Reads an `AiConnectionTestResultDto`.
AiConnectionTestResult aiConnectionTestResultFromJson(Map<String, dynamic> json) => AiConnectionTestResult(
      succeeded: json['succeeded'] as bool? ?? false,
      reply: json['reply'] as String?,
      error: json['error'] as String?,
      elapsedMilliseconds: (json['elapsedMilliseconds'] as num?)?.toInt() ?? 0,
    );

/// Reads an `AuthenticationSettingsDto`.
AuthenticationSettings authenticationSettingsFromJson(Map<String, dynamic> json) =>
    AuthenticationSettings(
      provider: enumFromJson(
        json['provider'],
        AuthProvider.values,
        _authProviderNames,
        AuthProvider.googleWorkspace,
      ),
      clientId: json['clientId'] as String?,
      authority: json['authority'] as String?,
      tenantId: json['tenantId'] as String?,
      hostedDomain: json['hostedDomain'] as String?,
      isEnabled: json['isEnabled'] as bool? ?? false,
      hasClientSecret: json['hasClientSecret'] as bool? ?? false,
      adminEmails: (json['adminEmails'] as List<dynamic>? ?? const []).cast<String>(),
    );

/// Reads one `AdministratorDto`.
Administrator administratorFromJson(Map<String, dynamic> json) => Administrator(
      email: json['email'] as String? ?? '',
      addedBy: json['addedBy'] as String?,
      addedUtc: dateTimeFromJson(json['addedUtc']),
    );

/// Reads the administrators list; an absent or null body is an empty list.
List<Administrator> administratorsFromJson(Object? json) => [
      for (final entry in (json as List<dynamic>? ?? const [])) administratorFromJson(entry as Map<String, dynamic>),
    ];

/// Reads an `AuditSettingsDto`.
AuditSettings auditSettingsFromJson(Map<String, dynamic> json) => AuditSettings(
      provider: enumFromJson(
        json['provider'],
        AuditProvider.values,
        _auditProviderNames,
        AuditProvider.datadog,
      ),
      isEnabled: json['isEnabled'] as bool? ?? false,
      endpoint: json['endpoint'] as String?,
      region: json['region'] as String?,
      clientId: json['clientId'] as String?,
      hasSecret: json['hasSecret'] as bool? ?? false,
      tenantId: json['tenantId'] as String?,
      projectId: json['projectId'] as String?,
      logGroup: json['logGroup'] as String?,
      dataCollectionRuleId: json['dataCollectionRuleId'] as String?,
      stream: json['stream'] as String?,
      index: json['index'] as String?,
    );

/// Reads a `GitHubSettingsDto`.
GitHubSettings gitHubSettingsFromJson(Map<String, dynamic> json) => GitHubSettings(
      agentPackageRepository: json['agentPackageRepository'] as String? ?? '',
      isAgentPackageRepositoryDefault: json['isAgentPackageRepositoryDefault'] as bool? ?? false,
      scriptApprovalRepository: json['scriptApprovalRepository'] as String? ?? '',
      isScriptApprovalRepositoryDefault: json['isScriptApprovalRepositoryDefault'] as bool? ?? false,
      hasApiToken: json['hasApiToken'] as bool? ?? false,
      hasScriptApprovalToken: json['hasScriptApprovalToken'] as bool? ?? false,
      gitHubAppSlug: json['gitHubAppSlug'] as String?,
      gitHubAppOwner: json['gitHubAppOwner'] as String?,
      isGitHubAppInstalled: json['isGitHubAppInstalled'] as bool? ?? false,
    );

/// Reads a `GitHubAppManifestDto`.
GitHubAppManifest gitHubAppManifestFromJson(Map<String, dynamic> json) => GitHubAppManifest(
      createUrl: json['createUrl'] as String? ?? '',
      manifest: json['manifest'] as String? ?? '',
    );

/// Reads a `VantaSettingsDto`.
VantaSettings vantaSettingsFromJson(Map<String, dynamic> json) => VantaSettings(
      enabled: json['enabled'] as bool? ?? false,
      clientId: json['clientId'] as String? ?? '',
      hasClientSecret: json['hasClientSecret'] as bool? ?? false,
      apiBaseUrl: json['apiBaseUrl'] as String? ?? '',
      isApiBaseUrlDefault: json['isApiBaseUrlDefault'] as bool? ?? false,
      vulnerableComponentResourceId: json['vulnerableComponentResourceId'] as String? ?? '',
      packageVulnerabilityResourceId: json['packageVulnerabilityResourceId'] as String? ?? '',
      consoleBaseUrl: json['consoleBaseUrl'] as String? ?? '',
      severity: (json['severity'] as num?)?.toDouble() ?? 5.0,
      syncIntervalHours: (json['syncIntervalHours'] as num?)?.toInt() ?? 24,
      isConfigured: json['isConfigured'] as bool? ?? false,
    );

/// Reads a `DeviceInvestigationSettingsDto` (`Kintsugi.Application/DeviceInvestigations/`).
DeviceInvestigationSettings deviceInvestigationSettingsFromJson(Map<String, dynamic> json) => DeviceInvestigationSettings(
      enabled: json['enabled'] as bool? ?? false,
      hasSlackWebhook: json['hasSlackWebhook'] as bool? ?? false,
      hasCveAlertWebhook: json['hasCveAlertWebhook'] as bool? ?? false,
      consoleBaseUrl: json['consoleBaseUrl'] as String?,
      // A server older than the fixes sends neither, and has none: read each as what it will default to.
      scheduleMemoryTest: json['scheduleMemoryTest'] as bool? ?? false,
      installDeviceUpdates: json['installDeviceUpdates'] as bool? ?? true,
      repairSystemFiles: json['repairSystemFiles'] as bool? ?? true,
      reinstallWindows: json['reinstallWindows'] as bool? ?? true,
      installMakerBios: json['installMakerBios'] as bool? ?? false,
    );

/// Reads a `VantaSyncStatusDto`.
VantaSyncStatus vantaSyncStatusFromJson(Map<String, dynamic> json) => VantaSyncStatus(
      running: json['running'] as bool? ?? false,
      startedUtc: dateTimeFromJson(json['startedUtc']),
      completedUtc: dateTimeFromJson(json['completedUtc']),
      lastRunSucceeded: json['lastRunSucceeded'] as bool?,
      componentCount: (json['componentCount'] as num?)?.toInt() ?? 0,
      packageCount: (json['packageCount'] as num?)?.toInt() ?? 0,
      message: json['message'] as String?,
    );

/// Reads an `OutlookSignatureSourceDto` (`Kintsugi.Application/OutlookSignatures/`), from
/// `GET`/`PUT /api/admin/outlook-signature-source`.
OutlookSignatureSource outlookSignatureSourceFromJson(Map<String, dynamic> json) => OutlookSignatureSource(
      enabled: json['enabled'] as bool? ?? false,
      endpointUrl: json['endpointUrl'] as String?,
      windowsUsernameSuffix: json['windowsUsernameSuffix'] as String? ?? '',
      isConfigured: json['isConfigured'] as bool? ?? false,
      lastPullUtc: dateTimeFromJson(json['lastPullUtc']),
      lastPullStatus: json['lastPullStatus'] as String?,
      lastPullCount: (json['lastPullCount'] as num?)?.toInt(),
      lastError: json['lastError'] as String?,
      copyCount: (json['copyCount'] as num?)?.toInt() ?? 0,
      lastPullSkipped: (json['lastPullSkipped'] as num?)?.toInt() ?? 0,
      lastPullSkippedReason: json['lastPullSkippedReason'] as String?,
    );

/// Reads the answer of `GET`/`PUT /api/admin/asset-register`.
AssetRegisterSettings assetRegisterSettingsFromJson(Map<String, dynamic> json) => AssetRegisterSettings(
      enabled: json['enabled'] as bool? ?? false,
      endpointUrl: json['endpointUrl'] as String?,
      healthAudience: json['healthAudience'] as String?,
      healthCallers: stringListFromJson(json['healthCallers']),
      horizonCallers: stringListFromJson(json['horizonCallers']),
      kevCallers: stringListFromJson(json['kevCallers']),
      removalCallers: stringListFromJson(json['removalCallers']),
      lastPullUtc: dateTimeFromJson(json['lastPullUtc']),
      lastPullStatus: json['lastPullStatus'] as String?,
      lastPullCount: (json['lastPullCount'] as num?)?.toInt(),
      lastError: json['lastError'] as String?,
      heldCount: (json['heldCount'] as num?)?.toInt() ?? 0,
    );

/// Reads the answer of `POST /api/admin/asset-register/pull`, which is a null body when the pull is not
/// enabled here: nothing was asked of the register.
AssetRegisterPullResult? assetRegisterPullResultFromJson(Object? json) => switch (json) {
      final Map<String, dynamic> map => AssetRegisterPullResult(
          status: map['status'] as String? ?? 'error',
          count: (map['count'] as num?)?.toInt() ?? 0,
          error: map['error'] as String?,
        ),
      _ => null,
    };

/// Reads a `WarrantySettingsDto`, from `GET`/`PUT /api/admin/warranty-settings`.
WarrantySettings warrantySettingsFromJson(Map<String, dynamic> json) => WarrantySettings(
      enabled: json['enabled'] as bool? ?? false,
      hpClientId: json['hpClientId'] as String?,
      hasHpClientSecret: json['hasHpClientSecret'] as bool? ?? false,
      surfaceTenantId: json['surfaceTenantId'] as String?,
      surfaceClientId: json['surfaceClientId'] as String?,
      hasSurfaceClientSecret: json['hasSurfaceClientSecret'] as bool? ?? false,
      hasSurfaceSubscriptionKey: json['hasSurfaceSubscriptionKey'] as bool? ?? false,
      isHpConfigured: json['isHpConfigured'] as bool? ?? false,
      isSurfaceConfigured: json['isSurfaceConfigured'] as bool? ?? false,
      snipeItUrl: json['snipeItUrl'] as String?,
      hasSnipeItToken: json['hasSnipeItToken'] as bool? ?? false,
      isSnipeItConfigured: json['isSnipeItConfigured'] as bool? ?? false,
      surfaceEnrolledUtc: dateTimeFromJson(json['surfaceEnrolledUtc']),
      lastRunUtc: dateTimeFromJson(json['lastRunUtc']),
      lastRunSummary: json['lastRunSummary'] as String?,
      lastError: json['lastError'] as String?,
      hostsWithWarrantyDate: (json['hostsWithWarrantyDate'] as num?)?.toInt() ?? 0,
    );

/// Reads a `PatchingPolicySettingsDto`.
PatchingPolicySettings patchingPolicyFromJson(Map<String, dynamic> json) => PatchingPolicySettings(
      intervalValue: (json['intervalValue'] as num?)?.toInt() ?? 7,
      intervalUnit: timeUnitFromJson(json['intervalUnit']),
      delayValue: (json['delayValue'] as num?)?.toInt() ?? 1,
      delayUnit: timeUnitFromJson(json['delayUnit']),
      maxDelayCount: (json['maxDelayCount'] as num?)?.toInt() ?? 3,
      organisationName: json['organisationName'] as String?,
      // base64, because that is how System.Text.Json writes a byte[]. The Windows agent reads the
      // same key off `GET /api/patching-policy` (clients/windows-agent/src/policy.rs).
      organisationLogoPng: switch (json['organisationLogoPng']) {
        final String encoded => base64Decode(encoded),
        _ => null,
      },
      windowsTargetRelease: json['windowsTargetRelease'] as String?,
      manageWindowsUpdate: json['manageWindowsUpdate'] as bool? ?? false,
      windowsDiskCleanup: windowsDiskCleanupFromJson(json['windowsDiskCleanup']),
    );

/// Reads `WindowsDiskCleanupDto`. Absent (an older server) is the defaults: off.
WindowsDiskCleanup windowsDiskCleanupFromJson(Object? raw) {
  if (raw is! Map<String, dynamic>) return const WindowsDiskCleanup();
  const d = WindowsDiskCleanup();
  return WindowsDiskCleanup(
    enabled: raw['enabled'] as bool? ?? d.enabled,
    freeSpaceGb: (raw['freeSpaceGb'] as num?)?.toInt() ?? d.freeSpaceGb,
    deleteProfiles: raw['deleteProfiles'] as bool? ?? d.deleteProfiles,
    profileDays: (raw['profileDays'] as num?)?.toInt() ?? d.profileDays,
    removeOrphanFolders: raw['removeOrphanFolders'] as bool? ?? d.removeOrphanFolders,
    deleteOldDownloads: raw['deleteOldDownloads'] as bool? ?? d.deleteOldDownloads,
    downloadsDays: (raw['downloadsDays'] as num?)?.toInt() ?? d.downloadsDays,
  );
}

/// Writes an `UpdatePatchingPolicySettingsCommand`.
Map<String, Object?> patchingPolicyToJson(PatchingPolicySettings settings) => {
      'intervalValue': settings.intervalValue,
      // Ordinals, and this pair is the clearest case of why: all three Rust agents read
      // `interval_unit` off the policy as a `u8` (see clients/*/src/policy.rs).
      'intervalUnit': settings.intervalUnit.index,
      'delayValue': settings.delayValue,
      'delayUnit': settings.delayUnit.index,
      'maxDelayCount': settings.maxDelayCount,
      // Both sent on every save, unchanged or not: the command reads a missing or null key as
      // "clear it", so a save that sent only what was edited would drop the logo.
      'organisationName': settings.organisationName,
      'organisationLogoPng': switch (settings.organisationLogoPng) {
        final Uint8List bytes => base64Encode(bytes),
        null => null,
      },
      // Sent on every save for the same reason: missing or null turns feature upgrades off.
      'windowsTargetRelease': settings.windowsTargetRelease,
      // The command leaves this one as it is when missing, but it is sent anyway so the body stays the command's shape.
      'manageWindowsUpdate': settings.manageWindowsUpdate,
      // Missing leaves the clean-up as it is on the server; sent whole anyway, like the switch above.
      'windowsDiskCleanup': {
        'enabled': settings.windowsDiskCleanup.enabled,
        'freeSpaceGb': settings.windowsDiskCleanup.freeSpaceGb,
        'deleteProfiles': settings.windowsDiskCleanup.deleteProfiles,
        'profileDays': settings.windowsDiskCleanup.profileDays,
        'removeOrphanFolders': settings.windowsDiskCleanup.removeOrphanFolders,
        'deleteOldDownloads': settings.windowsDiskCleanup.deleteOldDownloads,
        'downloadsDays': settings.windowsDiskCleanup.downloadsDays,
      },
    };

PatchingTimeUnit timeUnitFromJson(Object? raw) =>
    enumFromJson(raw, PatchingTimeUnit.values, _timeUnitNames, PatchingTimeUnit.days);

/// Reads a `GooseCliStatus`.
GooseCliStatus gooseCliStatusFromJson(Map<String, dynamic> json) => GooseCliStatus(
      isAvailable: json['isAvailable'] as bool? ?? false,
      version: json['version'] as String?,
      error: json['error'] as String?,
    );

/// Reads a `ClaudeAgentSdkStatus`.
ClaudeAgentSdkStatus claudeAgentSdkStatusFromJson(Map<String, dynamic> json) => ClaudeAgentSdkStatus(
      isAvailable: json['isAvailable'] as bool? ?? false,
      version: json['version'] as String?,
      error: json['error'] as String?,
    );

/// Reads a `FalconSettingsDto` (`GET`/`PUT /api/admin/falcon-settings`).
FalconSettings falconSettingsFromJson(Map<String, dynamic> json) => FalconSettings(
      enabled: json['enabled'] as bool? ?? false,
      clientId: json['clientId'] as String? ?? '',
      hasClientSecret: json['hasClientSecret'] as bool? ?? false,
      apiBaseUrl: json['apiBaseUrl'] as String? ?? '',
      isApiBaseUrlDefault: json['isApiBaseUrlDefault'] as bool? ?? true,
      graceHours: (json['graceHours'] as num?)?.toInt() ?? 48,
      isConfigured: json['isConfigured'] as bool? ?? false,
      lastSyncUtc: dateTimeFromJson(json['lastSyncUtc']),
      lastSyncStatus: json['lastSyncStatus'] as String?,
      lastSyncFindings: (json['lastSyncFindings'] as num?)?.toInt(),
      lastSyncUnmatched: (json['lastSyncUnmatched'] as num?)?.toInt(),
      lastSyncStale: (json['lastSyncStale'] as num?)?.toInt(),
      lastError: json['lastError'] as String?,
      lastErrorUtc: dateTimeFromJson(json['lastErrorUtc']),
      lastConnectedUtc: dateTimeFromJson(json['lastConnectedUtc']),
      browserUpdateApps: stringListFromJson(json['browserUpdateApps']),
      lastSyncDevices: (json['lastSyncDevices'] as num?)?.toInt(),
    );
