import 'dart:typed_data';

import 'package:equatable/equatable.dart';

import 'enums.dart';

/// Mirrors `AiAgentSettingsDto`.
class AiAgentSettings extends Equatable {
  const AiAgentSettings({
    required this.provider,
    required this.model,
    required this.baseUrl,
    required this.isEnabled,
    required this.hasApiKey,
    this.webSearchBackend = WebSearchBackend.none,
    this.hasWebSearchApiKey = false,
    this.webSearchBaseUrl,
  });

  final AiProvider provider;
  final String? model;
  final String? baseUrl;
  final bool isEnabled;

  /// Whether a key is stored. The key itself never reaches this client, which is what lets the
  /// form honestly offer "leave blank to keep the current one".
  final bool hasApiKey;

  /// The search service behind Kintsugi's own `web_search` tool.
  final WebSearchBackend webSearchBackend;
  final bool hasWebSearchApiKey;
  final String? webSearchBaseUrl;

  @override
  List<Object?> get props =>
      [provider, model, baseUrl, isEnabled, hasApiKey, webSearchBackend, hasWebSearchApiKey, webSearchBaseUrl];
}

/// Mirrors `AiConnectionDto`.
class AiConnection extends Equatable {
  const AiConnection({
    required this.id,
    required this.name,
    required this.catalogProviderId,
    required this.protocol,
    required this.baseUrl,
    required this.authMode,
    required this.hasApiKey,
    required this.googleCloudProject,
    required this.googleCloudLocation,
    required this.useHostedWebSearch,
  });

  final String id;
  final String name;
  final String? catalogProviderId;
  final AiWireProtocol protocol;
  final String? baseUrl;
  final AiAuthMode authMode;
  final bool hasApiKey;
  final String? googleCloudProject;
  final String? googleCloudLocation;
  final bool useHostedWebSearch;

  /// Where requests go, as a person would describe it.
  String get endpointLabel => authMode == AiAuthMode.googleCloud && googleCloudProject != null
      ? 'Vertex AI · $googleCloudProject · $googleCloudLocation'
      : baseUrl ?? 'protocol default';

  @override
  List<Object?> get props => [
        id,
        name,
        catalogProviderId,
        protocol,
        baseUrl,
        authMode,
        hasApiKey,
        googleCloudProject,
        googleCloudLocation,
        useHostedWebSearch,
      ];
}

/// What the connection editor sends. A null [id] creates; a null [apiKey] keeps the stored key.
class AiConnectionDraft {
  const AiConnectionDraft({
    required this.id,
    required this.name,
    required this.catalogProviderId,
    required this.protocol,
    required this.baseUrl,
    required this.authMode,
    required this.apiKey,
    required this.googleCloudProject,
    required this.googleCloudLocation,
    required this.useHostedWebSearch,
  });

  final String? id;
  final String name;
  final String? catalogProviderId;
  final AiWireProtocol protocol;
  final String? baseUrl;
  final AiAuthMode authMode;
  final String? apiKey;
  final String? googleCloudProject;
  final String? googleCloudLocation;
  final bool useHostedWebSearch;
}

/// Mirrors `AiFeatureRouteDto`.
class AiFeatureRoute extends Equatable {
  const AiFeatureRoute({required this.feature, required this.connectionId, required this.model});

  final AiFeature feature;
  final String connectionId;
  final String model;

  @override
  List<Object?> get props => [feature, connectionId, model];
}

/// Mirrors `AiRoutingDto`.
class AiRouting extends Equatable {
  const AiRouting({required this.connections, required this.routes});

  final List<AiConnection> connections;
  final List<AiFeatureRoute> routes;

  AiFeatureRoute? routeFor(AiFeature feature) => routes.where((r) => r.feature == feature).firstOrNull;

  AiConnection? connection(String id) => connections.where((c) => c.id == id).firstOrNull;

  /// The server's fallback chain (`AiProviderSettings.RouteFor`): which route a feature actually
  /// runs on when it has none of its own.
  AiFeatureRoute? effectiveRouteFor(AiFeature feature) {
    final chain = switch (feature) {
      AiFeature.deviceInvestigation => [AiFeature.deviceInvestigation, AiFeature.scriptRepair, AiFeature.scriptResearch],
      AiFeature.failureClassification => [AiFeature.failureClassification, AiFeature.scriptRepair, AiFeature.scriptResearch],
      AiFeature.cpeSuggestion => [AiFeature.cpeSuggestion, AiFeature.scriptRepair, AiFeature.scriptResearch],
      AiFeature.containmentAdvice => [AiFeature.containmentAdvice, AiFeature.scriptResearch],
      AiFeature.scriptRepair => [AiFeature.scriptRepair, AiFeature.scriptResearch],
      AiFeature.scriptResearch => [AiFeature.scriptResearch],
    };
    for (final candidate in chain) {
      final route = routeFor(candidate);
      if (route != null) return route;
    }
    return null;
  }

  @override
  List<Object?> get props => [connections, routes];
}

/// Mirrors `AiCatalogModelDto`.
class AiCatalogModel extends Equatable {
  const AiCatalogModel({
    required this.id,
    required this.name,
    required this.protocol,
    required this.toolCall,
    required this.reasoning,
    required this.contextLimit,
  });

  final String id;
  final String name;
  final AiWireProtocol protocol;
  final bool toolCall;
  final bool reasoning;
  final int? contextLimit;

  @override
  List<Object?> get props => [id, name, protocol, toolCall, reasoning, contextLimit];
}

/// Mirrors `AiCatalogProviderDto`.
class AiCatalogProvider extends Equatable {
  const AiCatalogProvider({
    required this.id,
    required this.name,
    required this.protocol,
    required this.defaultBaseUrl,
    required this.requiresApiKey,
    required this.usesGoogleCloud,
    required this.docUrl,
    required this.models,
  });

  final String id;
  final String name;
  final AiWireProtocol protocol;
  final String? defaultBaseUrl;
  final bool requiresApiKey;
  final bool usesGoogleCloud;
  final String? docUrl;
  final List<AiCatalogModel> models;

  @override
  List<Object?> get props => [id, name, protocol, defaultBaseUrl, requiresApiKey, usesGoogleCloud, docUrl, models];
}

/// Mirrors `AiCatalogDto`.
class AiCatalog extends Equatable {
  const AiCatalog({required this.fetchedAt, required this.isStale, required this.providers});

  static const empty = AiCatalog(fetchedAt: null, isStale: false, providers: []);

  final DateTime? fetchedAt;
  final bool isStale;
  final List<AiCatalogProvider> providers;

  AiCatalogProvider? provider(String? id) => id == null ? null : providers.where((p) => p.id == id).firstOrNull;

  @override
  List<Object?> get props => [fetchedAt, isStale, providers];
}

/// Mirrors `AiConnectionTestResultDto`.
class AiConnectionTestResult extends Equatable {
  const AiConnectionTestResult({
    required this.succeeded,
    required this.reply,
    required this.error,
    required this.elapsedMilliseconds,
  });

  final bool succeeded;
  final String? reply;
  final String? error;
  final int elapsedMilliseconds;

  @override
  List<Object?> get props => [succeeded, reply, error, elapsedMilliseconds];
}

/// Mirrors `AuthenticationSettingsDto`.
class AuthenticationSettings extends Equatable {
  const AuthenticationSettings({
    required this.provider,
    required this.clientId,
    required this.authority,
    required this.tenantId,
    required this.hostedDomain,
    required this.isEnabled,
    required this.hasClientSecret,
    required this.adminEmails,
  });

  final AuthProvider provider;
  final String? clientId;
  final String? authority;
  final String? tenantId;
  final String? hostedDomain;
  final bool isEnabled;
  final bool hasClientSecret;

  /// Who may use the site once sign-in is required. Empty means every signed-in user is an
  /// administrator, which is also what a server that predates the list reports.
  final List<String> adminEmails;

  @override
  List<Object?> get props => [
        provider,
        clientId,
        authority,
        tenantId,
        hostedDomain,
        isEnabled,
        hasClientSecret,
        adminEmails,
      ];
}

/// Mirrors `AdministratorDto`: one entry of the administrators list, with who added it and when.
class Administrator extends Equatable {
  const Administrator({required this.email, required this.addedBy, required this.addedUtc});

  final String email;

  /// The email of whoever added this one. Null when that is not known: the entry predates tracking,
  /// or was typed into the Authentication screen's list, which does not know who is saving.
  final String? addedBy;

  /// When it was added; null when that is not known.
  final DateTime? addedUtc;

  @override
  List<Object?> get props => [email, addedBy, addedUtc];
}

/// Mirrors `AuditSettingsDto`.
///
/// Which field a provider reads is documented on the C# entity `AuditSettings`; the ones the
/// selected provider does not use arrive null. The secret is never carried — [hasSecret] reports
/// only whether one is stored.
class AuditSettings extends Equatable {
  const AuditSettings({
    required this.provider,
    required this.isEnabled,
    required this.endpoint,
    required this.region,
    required this.clientId,
    required this.hasSecret,
    required this.tenantId,
    required this.projectId,
    required this.logGroup,
    required this.dataCollectionRuleId,
    required this.stream,
    required this.index,
  });

  final AuditProvider provider;
  final bool isEnabled;
  final String? endpoint;
  final String? region;
  final String? clientId;
  final bool hasSecret;
  final String? tenantId;
  final String? projectId;
  final String? logGroup;
  final String? dataCollectionRuleId;
  final String? stream;
  final String? index;

  @override
  List<Object?> get props => [
        provider,
        isEnabled,
        endpoint,
        region,
        clientId,
        hasSecret,
        tenantId,
        projectId,
        logGroup,
        dataCollectionRuleId,
        stream,
        index,
      ];
}

/// Mirrors `GitHubSettingsDto`.
class GitHubSettings extends Equatable {
  const GitHubSettings({
    required this.agentPackageRepository,
    required this.isAgentPackageRepositoryDefault,
    required this.scriptApprovalRepository,
    required this.isScriptApprovalRepositoryDefault,
    required this.hasApiToken,
    required this.hasScriptApprovalToken,
    this.gitHubAppSlug,
    this.gitHubAppOwner,
    this.isGitHubAppInstalled = false,
  });

  /// The effective value, defaults included, rather than a blank — the operator should see which
  /// repository this server is actually pointed at.
  final String agentPackageRepository;

  final bool isAgentPackageRepositoryDefault;
  final String scriptApprovalRepository;
  final bool isScriptApprovalRepositoryDefault;
  final bool hasApiToken;
  final bool hasScriptApprovalToken;

  /// The connected GitHub App's slug, or null when none is connected.
  final String? gitHubAppSlug;

  /// The account that owns the connected App — which is the only account its installation tokens
  /// can reach, so the screen sets it against the approval repository's owner.
  final String? gitHubAppOwner;

  /// Whether the App is installed, which is when it takes over from both tokens.
  final bool isGitHubAppInstalled;

  bool get hasGitHubApp => gitHubAppSlug != null;

  /// GitHub's own page for the App's installation — where an administrator installs it, or
  /// changes which repositories it can reach.
  String? get gitHubAppInstallUrl => gitHubAppSlug == null
      ? null
      : 'https://github.com/apps/${Uri.encodeComponent(gitHubAppSlug!)}/installations/new';

  @override
  List<Object?> get props => [
        agentPackageRepository,
        isAgentPackageRepositoryDefault,
        scriptApprovalRepository,
        isScriptApprovalRepositoryDefault,
        hasApiToken,
        hasScriptApprovalToken,
        gitHubAppSlug,
        gitHubAppOwner,
        isGitHubAppInstalled,
      ];
}

/// Mirrors `GitHubAppManifestDto`: GitHub's create-App page and the manifest to post to it.
class GitHubAppManifest extends Equatable {
  const GitHubAppManifest({required this.createUrl, required this.manifest});

  final String createUrl;

  /// The manifest JSON, posted as the form's `manifest` field.
  final String manifest;

  @override
  List<Object?> get props => [createUrl, manifest];
}

/// Mirrors `VantaSettingsDto`.
///
/// The client secret is never carried — [hasClientSecret] reports only whether one is stored, which
/// is what lets the form honestly offer "leave blank to keep the existing one".
class VantaSettings extends Equatable {
  const VantaSettings({
    required this.enabled,
    required this.clientId,
    required this.hasClientSecret,
    required this.apiBaseUrl,
    required this.isApiBaseUrlDefault,
    required this.vulnerableComponentResourceId,
    required this.packageVulnerabilityResourceId,
    required this.consoleBaseUrl,
    required this.severity,
    required this.syncIntervalHours,
    required this.isConfigured,
  });

  final bool enabled;
  final String clientId;
  final bool hasClientSecret;

  /// The effective value, default included — a FedRAMP tenant points this at api.vanta-gov.com.
  final String apiBaseUrl;
  final bool isApiBaseUrlDefault;

  final String vulnerableComponentResourceId;
  final String packageVulnerabilityResourceId;

  /// This server's own browser-facing address, which every synced record links back to.
  final String consoleBaseUrl;

  final double severity;
  final int syncIntervalHours;

  /// Whether a sync could run at all. Reported separately from [enabled] so "switched on but
  /// missing a resource ID" shows on the screen rather than being discovered as a nightly job that
  /// quietly does nothing.
  final bool isConfigured;

  @override
  List<Object?> get props => [
        enabled,
        clientId,
        hasClientSecret,
        apiBaseUrl,
        isApiBaseUrlDefault,
        vulnerableComponentResourceId,
        packageVulnerabilityResourceId,
        consoleBaseUrl,
        severity,
        syncIntervalHours,
        isConfigured,
      ];
}

/// Mirrors `VantaSyncStatusDto` — what the background sync is doing and how the last run went.
class VantaSyncStatus extends Equatable {
  const VantaSyncStatus({
    required this.running,
    required this.startedUtc,
    required this.completedUtc,
    required this.lastRunSucceeded,
    required this.componentCount,
    required this.packageCount,
    required this.message,
  });

  const VantaSyncStatus.unknown()
      : running = false,
        startedUtc = null,
        completedUtc = null,
        lastRunSucceeded = null,
        componentCount = 0,
        packageCount = 0,
        message = null;

  final bool running;
  final DateTime? startedUtc;
  final DateTime? completedUtc;

  /// Null before the first run of this server process — the status is held in memory, so a restart
  /// resets it. Not the same thing as a failure, and the screen says so.
  final bool? lastRunSucceeded;

  final int componentCount;
  final int packageCount;
  final String? message;

  @override
  List<Object?> get props => [
        running,
        startedUtc,
        completedUtc,
        lastRunSucceeded,
        componentCount,
        packageCount,
        message,
      ];
}

/// Mirrors `DeviceInvestigationSettingsDto`. The Slack webhook is a credential and is never carried:
/// [hasSlackWebhook] says only whether one is stored.
class DeviceInvestigationSettings extends Equatable {
  const DeviceInvestigationSettings({
    required this.enabled,
    required this.hasSlackWebhook,
    required this.consoleBaseUrl,
    this.scheduleMemoryTest = false,
    this.installDeviceUpdates = true,
    this.repairSystemFiles = true,
    this.reinstallWindows = true,
    this.installMakerBios = false,
    this.hasCveAlertWebhook = false,
  });

  final bool enabled;
  final bool hasSlackWebhook;

  /// Whether a separate webhook is stored for the alert about a new exploited CVE. When none is, that alert uses the main one.
  final bool hasCveAlertWebhook;

  /// The admin UI's address, for the alert's link to the device report. Null until one is saved.
  final String? consoleBaseUrl;

  /// Whether an investigation of a Windows PC schedules Windows Memory Diagnostic for its next restart.
  final bool scheduleMemoryTest;

  /// Whether an investigation of a Windows PC installs the driver and firmware updates Windows Update offers it.
  final bool installDeviceUpdates;

  /// The repair ladder's third step on a PC that kept crashing: DISM, SFC and a disk scan.
  final bool repairSystemFiles;

  /// The repair ladder's fourth step: Windows reinstalled over itself, keeping apps and files.
  final bool reinstallWindows;

  /// The repair ladder's second step: an HP's newest BIOS from Kintsugi's signed copy of HP's package, when Windows
  /// Update has not offered it yet. Off by default.
  final bool installMakerBios;

  @override
  List<Object?> get props =>
      [enabled, hasSlackWebhook, consoleBaseUrl, scheduleMemoryTest, installDeviceUpdates, repairSystemFiles, reinstallWindows, installMakerBios, hasCveAlertWebhook];
}

/// Mirrors `WindowsDiskCleanupDto`: the Windows agent's disk clean-up (`disk_cleanup.rs`), its switch and what it may delete.
/// The defaults are what a fleet has before anybody saves the policy: off, with NinjaOne's numbers.
class WindowsDiskCleanup extends Equatable {
  const WindowsDiskCleanup({
    this.enabled = false,
    this.freeSpaceGb = 10,
    this.deleteProfiles = true,
    this.profileDays = 15,
    this.removeOrphanFolders = true,
    this.deleteOldDownloads = true,
    this.downloadsDays = 30,
  });

  /// Whether it runs by itself, when the system drive is below [freeSpaceGb] or a Windows update repair waited for space.
  /// "Free up space now" on one device runs whatever this says.
  final bool enabled;
  final int freeSpaceGb;

  /// Whether a local profile nobody has signed in to for [profileDays] is deleted, with its folder.
  final bool deleteProfiles;
  final int profileDays;

  /// Whether a folder under C:\Users that no profile owns is deleted.
  final bool removeOrphanFolders;

  /// Whether what each person left in Downloads untouched for [downloadsDays] is deleted.
  final bool deleteOldDownloads;
  final int downloadsDays;

  @override
  List<Object?> get props =>
      [enabled, freeSpaceGb, deleteProfiles, profileDays, removeOrphanFolders, deleteOldDownloads, downloadsDays];
}

/// Mirrors `PatchingPolicySettingsDto`.
class PatchingPolicySettings extends Equatable {
  const PatchingPolicySettings({
    required this.intervalValue,
    required this.intervalUnit,
    required this.delayValue,
    required this.delayUnit,
    required this.maxDelayCount,
    this.organisationName,
    this.organisationLogoPng,
    this.windowsTargetRelease,
    this.manageWindowsUpdate = false,
    this.windowsDiskCleanup = const WindowsDiskCleanup(),
  });

  /// `PatchingPolicySettings.MaxOrganisationLogoBytes` on the server. Repeated here only so a logo
  /// that will be refused is refused when it is picked, not after Save is pressed.
  static const maxOrganisationLogoBytes = 64 * 1024;

  /// `PatchingPolicySettings.MaxOrganisationLogoPixels` on the server: the Windows agent will not
  /// decode a logo wider or taller than this, so the preview here would be the only place it showed.
  static const maxOrganisationLogoPixels = 1024;

  static const _pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

  final int intervalValue;
  final PatchingTimeUnit intervalUnit;
  final int delayValue;
  final PatchingTimeUnit delayUnit;

  /// How many times a required restart or reboot can be postponed before the agent must force it
  /// through. Zero means it can never be deferred.
  final int maxDelayCount;

  /// Who the Windows agent's end-user popups say they are from. Null for none.
  final String? organisationName;

  /// The PNG shown beside [organisationName] on those popups, decoded from the base64 the DTO
  /// carries. Null for none.
  final Uint8List? organisationLogoPng;

  /// The newest Windows feature release (`26H2`) Kintsugi may upgrade a Windows PC to, or null for none: no feature
  /// upgrades. `PatchingPolicySettings.WindowsTargetRelease` on the server.
  final String? windowsTargetRelease;

  /// Whether Kintsugi turns Windows' own automatic updates off on every Windows PC, so only its patching and restart policy
  /// install and restart. `PatchingPolicySettings.ManageWindowsUpdate` on the server.
  final bool manageWindowsUpdate;

  /// The Windows disk clean-up. `PatchingPolicySettings.WindowsDiskCleanup*` on the server.
  final WindowsDiskCleanup windowsDiskCleanup;

  /// [logoProblem]'s answer for a file over [maxOrganisationLogoBytes], also said for one the
  /// picker refused before reading it.
  static const logoTooLarge = 'The logo must be ${maxOrganisationLogoBytes ~/ 1024} KB or smaller.';

  /// Why [bytes] cannot be the logo, or null when they can — the rules
  /// `PatchingPolicySettings.UpdateBranding` enforces on the server, which still has the last word.
  static String? logoProblem(Uint8List bytes) {
    if (bytes.length > maxOrganisationLogoBytes) return logoTooLarge;
    for (var i = 0; i < _pngSignature.length; i++) {
      if (i >= bytes.length || bytes[i] != _pngSignature[i]) return 'The logo must be a PNG image.';
    }
    // IHDR is always the first chunk, so width and height are the big-endian words at 16 and 20.
    // Too short to hold one is left alone, as on the server: the preview shows it as undisplayable.
    if (bytes.length >= 24 && String.fromCharCodes(bytes.sublist(12, 16)) == 'IHDR') {
      final size = ByteData.sublistView(bytes, 16, 24);
      if (size.getUint32(0) > maxOrganisationLogoPixels || size.getUint32(4) > maxOrganisationLogoPixels) {
        return 'The logo must be at most $maxOrganisationLogoPixels × $maxOrganisationLogoPixels pixels.';
      }
    }
    return null;
  }

  @override
  List<Object?> get props => [
        intervalValue,
        intervalUnit,
        delayValue,
        delayUnit,
        maxDelayCount,
        organisationName,
        organisationLogoPng,
        windowsTargetRelease,
        manageWindowsUpdate,
        windowsDiskCleanup,
      ];
}

/// Mirrors `GooseCliStatus`.
class GooseCliStatus extends Equatable {
  const GooseCliStatus({required this.isAvailable, required this.version, required this.error});

  final bool isAvailable;
  final String? version;
  final String? error;

  @override
  List<Object?> get props => [isAvailable, version, error];
}

/// Where managed Outlook signatures are pulled from, and how the last hourly pull went. Mirrors
/// `OutlookSignatureSourceDto`. Nothing here is a credential: the server mints an ID token for its own
/// identity per pull, so there is no secret to keep or to mask.
class OutlookSignatureSource extends Equatable {
  const OutlookSignatureSource({
    required this.enabled,
    this.endpointUrl,
    required this.windowsUsernameSuffix,
    required this.isConfigured,
    this.lastPullUtc,
    this.lastPullStatus,
    this.lastPullCount,
    this.lastError,
    required this.copyCount,
    this.lastPullSkipped = 0,
    this.lastPullSkippedReason,
  });

  final bool enabled;
  final String? endpointUrl;
  final String windowsUsernameSuffix;

  /// Whether a pull could run if it were enabled.
  final bool isConfigured;

  /// Null until the first pull has run.
  final DateTime? lastPullUtc;

  /// `ok`, `disabled` (the source switched every copy off) or `error`; null before the first pull.
  final String? lastPullStatus;
  final int? lastPullCount;
  final String? lastError;

  /// How many signature copies this server holds now. An error keeps the previous pull's copies.
  final int copyCount;

  /// People the last successful pull skipped (a NUL in their signature), and why. Each one keeps the copy
  /// they had before. 0 and null when none were.
  final int lastPullSkipped;
  final String? lastPullSkippedReason;

  @override
  List<Object?> get props => [
        enabled,
        endpointUrl,
        windowsUsernameSuffix,
        isConfigured,
        lastPullUtc,
        lastPullStatus,
        lastPullCount,
        lastError,
        copyCount,
        lastPullSkipped,
        lastPullSkippedReason,
      ];
}

/// Where the asset register is read from, who may read host health back, and how the last hourly pull
/// went. Mirrors the answer of `GET /api/admin/asset-register`. Nothing here is a credential: the server
/// mints an ID token for its own identity per pull, with [endpointUrl] as the audience.
class AssetRegisterSettings extends Equatable {
  const AssetRegisterSettings({
    required this.enabled,
    this.endpointUrl,
    this.healthAudience,
    this.healthCallers = const [],
    this.horizonCallers = const [],
    this.kevCallers = const [],
    this.removalCallers = const [],
    this.lastPullUtc,
    this.lastPullStatus,
    this.lastPullCount,
    this.lastError,
    this.heldCount = 0,
  });

  final bool enabled;

  /// The register's feed. The pull's ID token carries this exact string as its audience.
  final String? endpointUrl;

  /// The audience a host-health caller's token must carry: what Kintsugi *accepts*, not what it mints.
  final String? healthAudience;

  /// Service-account emails allowed to read host health. Empty refuses everyone.
  final List<String> healthCallers;

  /// Service-account emails allowed to read the Horizon compliance feed. A list of its own: a host-health caller
  /// is not one by being on the other. Empty refuses everyone.
  final List<String> horizonCallers;
  /// Service-account emails allowed to read the known-exploited findings feed. A list of its own: a host-health caller
  /// is not one by being on the other. Empty refuses everyone.
  final List<String> kevCallers;

  /// Service-account emails allowed to ask Kintsugi to remove a host by serial (device decommission, IP-1257). A list of
  /// its own, and the most sensitive: each one can make Kintsugi uninstall its agent from an end-user device. Empty refuses everyone.
  final List<String> removalCallers;

  /// Null until the first pull has run.
  final DateTime? lastPullUtc;

  /// `ok`, `disabled` (the register said it has nothing to give) or `error`; null before the first pull.
  final String? lastPullStatus;
  final int? lastPullCount;
  final String? lastError;

  /// Asset records held now. A failed, disabled or short pull keeps them all.
  final int heldCount;

  @override
  List<Object?> get props => [
        enabled,
        endpointUrl,
        healthAudience,
        healthCallers,
        horizonCallers,
        kevCallers,
        removalCallers,
        lastPullUtc,
        lastPullStatus,
        lastPullCount,
        lastError,
        heldCount,
      ];
}

/// What "Pull now" did: the answer of `POST /api/admin/asset-register/pull`.
class AssetRegisterPullResult extends Equatable {
  const AssetRegisterPullResult({required this.status, required this.count, this.error});

  /// `ok`, `disabled` or `error`.
  final String status;
  final int count;
  final String? error;

  @override
  List<Object?> get props => [status, count, error];
}

/// Settings > Warranty: the HP and Microsoft Surface credentials the server looks warranty end dates up
/// with, by serial number, the Snipe-IT register it falls back to, and how the last lookup went. Mirrors
/// `WarrantySettingsDto`.
///
/// No secret is ever carried: the `has…` flags say only whether one is stored, which is what lets the form
/// offer "leave blank to keep it", as the Vanta screen does.
class WarrantySettings extends Equatable {
  const WarrantySettings({
    required this.enabled,
    this.hpClientId,
    required this.hasHpClientSecret,
    this.surfaceTenantId,
    this.surfaceClientId,
    required this.hasSurfaceClientSecret,
    required this.hasSurfaceSubscriptionKey,
    required this.isHpConfigured,
    required this.isSurfaceConfigured,
    this.snipeItUrl,
    this.hasSnipeItToken = false,
    this.isSnipeItConfigured = false,
    this.surfaceEnrolledUtc,
    this.lastRunUtc,
    this.lastRunSummary,
    this.lastError,
    required this.hostsWithWarrantyDate,
  });

  final bool enabled;
  final String? hpClientId;
  final bool hasHpClientSecret;
  final String? surfaceTenantId;
  final String? surfaceClientId;
  final bool hasSurfaceClientSecret;
  final bool hasSurfaceSubscriptionKey;

  /// Whether that vendor has what a lookup needs. One that has not is skipped, not failed.
  final bool isHpConfigured;
  final bool isSurfaceConfigured;

  /// Snipe-IT's address and whether a token is stored. The register dates any host no manufacturer did.
  final String? snipeItUrl;
  final bool hasSnipeItToken;
  final bool isSnipeItConfigured;

  /// When this tenant was enrolled with Microsoft's Surface API; its first data can take 5 business days.
  final DateTime? surfaceEnrolledUtc;

  /// Null until the first lookup has run.
  final DateTime? lastRunUtc;
  final String? lastRunSummary;
  final String? lastError;
  final int hostsWithWarrantyDate;

  @override
  List<Object?> get props => [
        enabled,
        hpClientId,
        hasHpClientSecret,
        surfaceTenantId,
        surfaceClientId,
        hasSurfaceClientSecret,
        hasSurfaceSubscriptionKey,
        isHpConfigured,
        isSurfaceConfigured,
        snipeItUrl,
        hasSnipeItToken,
        isSnipeItConfigured,
        surfaceEnrolledUtc,
        lastRunUtc,
        lastRunSummary,
        lastError,
        hostsWithWarrantyDate,
      ];
}

/// Mirrors `ClaudeAgentSdkStatus`. Same three fields as [GooseCliStatus] and deliberately not the
/// same type: they answer the same question about different things, and `version` here is the
/// version of the `claude` binary installed in the API image.
class ClaudeAgentSdkStatus extends Equatable {
  const ClaudeAgentSdkStatus({
    required this.isAvailable,
    required this.version,
    required this.error,
  });

  final bool isAvailable;
  final String? version;
  final String? error;

  @override
  List<Object?> get props => [isAvailable, version, error];
}

/// One department's special treatment by the restart policy — `RestartDepartmentRuleDto`.
class RestartDepartmentRule extends Equatable {
  const RestartDepartmentRule({
    required this.department,
    required this.treatment,
    this.deadlineHours,
    this.advanceNoticeHours = RestartPolicySettings.defaultAdvanceNoticeHours,
  });

  /// As the inventory (Snipe-IT) spells it. The server matches exactly, ignoring case and spaces.
  final String department;
  final RestartTreatment treatment;

  /// A deadline of their own in hours, in place of the fleet's. Null keeps the fleet's.
  final int? deadlineHours;

  /// For [RestartTreatment.advanceNotice]: how many hours before the restart the heads-up goes out.
  final int advanceNoticeHours;

  @override
  List<Object?> get props => [department, treatment, deadlineHours, advanceNoticeHours];
}

/// The restart policy for Windows hosts — `RestartPolicySettingsDto`: the fleet's numbers, and the departments that are
/// treated differently.
class RestartPolicySettings extends Equatable {
  const RestartPolicySettings({
    required this.deadlineHours,
    required this.quietHours,
    required this.snoozeOptions,
    required this.busyExtensionHours,
    required this.finalWarningMinutes,
    required this.countdownMinutes,
    required this.deferDuringCalls,
    this.departmentRules = const [],
    this.knownDepartments = const [],
    this.rollout = RestartRollout.off,
    this.maxUptimeDays = 0,
  });

  /// `RestartPolicySettings.AllowedSnoozeOptions` on the server, in the words the agent reads.
  static const allowedSnoozeOptions = ['1h', '4h', 'tonight'];

  /// `RestartDepartmentRule.DefaultAdvanceNoticeHours`.
  static const defaultAdvanceNoticeHours = 24;

  final int deadlineHours;
  final String quietHours;
  final List<String> snoozeOptions;
  final int busyExtensionHours;
  final int finalWarningMinutes;
  final int countdownMinutes;
  final bool deferDuringCalls;
  final List<RestartDepartmentRule> departmentRules;

  /// The departments the hosts are filed under, so a rule is chosen and not typed. Read-only: not sent back.
  final List<String> knownDepartments;

  /// Whether the policy shows anything or restarts anything, for every Windows PC. Off until an administrator chooses.
  final RestartRollout rollout;

  /// A PC up this many days needs a restart as if it had installed updates. 0 is off.
  final int maxUptimeDays;

  @override
  List<Object?> get props => [
        deadlineHours,
        quietHours,
        snoozeOptions,
        busyExtensionHours,
        finalWarningMinutes,
        countdownMinutes,
        deferDuringCalls,
        departmentRules,
        knownDepartments,
        rollout,
        maxUptimeDays,
      ];
}

/// Mirrors `FalconSettingsDto`: the CrowdStrike Falcon connection, and how the last known-exploited sync went.
///
/// The client secret is never carried, only [hasClientSecret], as on Vanta.
class FalconSettings extends Equatable {
  const FalconSettings({
    required this.enabled,
    required this.clientId,
    required this.hasClientSecret,
    required this.apiBaseUrl,
    required this.isApiBaseUrlDefault,
    required this.graceHours,
    required this.isConfigured,
    this.lastSyncUtc,
    this.lastSyncStatus,
    this.lastSyncFindings,
    this.lastSyncUnmatched,
    this.lastSyncStale,
    this.lastError,
    this.browserUpdateApps = const [],
    this.lastSyncDevices,
    this.lastErrorUtc,
    this.lastConnectedUtc,
  });

  final bool enabled;
  final String clientId;
  final bool hasClientSecret;

  /// The address the secret is sent to. Empty until a cloud region has been chosen: a blank address no longer means US-1.
  final String apiBaseUrl;
  final bool isApiBaseUrlDefault;

  /// How long Falcon may take to close a finding before Kintsugi calls it a mismatch.
  final int graceHours;
  final bool isConfigured;

  final DateTime? lastSyncUtc;

  /// `ok`, `error`, or null when no sync has run.
  final String? lastSyncStatus;
  final int? lastSyncFindings;
  final int? lastSyncUnmatched;
  final int? lastSyncStale;
  /// The last CrowdStrike connection problem, in words, and when it happened. Cleared by any call that works.
  final String? lastError;
  final DateTime? lastErrorUtc;

  /// When any CrowdStrike call last worked.
  final DateTime? lastConnectedUtc;

  /// How many devices the last good device-list pull held (IP-1320). [lastSyncUtc], [lastSyncStatus] and [lastError] now describe
  /// that pull: the findings sync that used to write them is gone.
  final int? lastSyncDevices;

  /// The browsers (`chrome`, `edge`) Kintsugi may update when a known-exploited finding names them.
  final List<String> browserUpdateApps;

  @override
  List<Object?> get props => [
        enabled,
        clientId,
        hasClientSecret,
        apiBaseUrl,
        isApiBaseUrlDefault,
        graceHours,
        isConfigured,
        lastSyncUtc,
        lastSyncStatus,
        lastSyncFindings,
        lastSyncUnmatched,
        lastSyncStale,
        lastError,
        lastErrorUtc,
        lastConnectedUtc,
        browserUpdateApps,
        lastSyncDevices,
      ];
}
