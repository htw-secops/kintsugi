/// The boundary between this app's own logic and the API.
///
/// Every interface here is narrow on purpose — one screen's worth, or one settings page's worth —
/// rather than one repository per layer or one god interface for the whole API. A BLoC that only
/// reads hosts should not be able to see the route that signs a script, and the four settings
/// screens genuinely have nothing to do with each other beyond both being settings.
///
/// The implementations live in `lib/data/repositories/`, and `lib/core/di/injection.dart` is the
/// only file that names one.
library;

import 'dart:typed_data';

import '../entities/falcon_repair_route.dart';
import '../entities/agent_package.dart';
import '../entities/appearance.dart';
import '../entities/ai_usage.dart';
import '../entities/application.dart';
import '../entities/autonomy.dart';
import '../entities/fleet_coverage.dart';
import '../entities/cve_remediation.dart';
import '../entities/device_report.dart';
import '../entities/baseline.dart';
import '../entities/bitlocker_key.dart';
import '../entities/enums.dart';
import '../entities/cve_impact.dart';
import '../entities/exposed_application.dart';
import '../entities/kev_coverage_gaps.dart';
import '../entities/remediation.dart';
import '../entities/location.dart';
import '../entities/hardware_inventory.dart';
import '../entities/host.dart';
import '../entities/host_exploited.dart';
import '../entities/security_agent_install.dart';
import '../entities/managed_application.dart';
import '../entities/host_activity.dart';
import '../entities/update_history.dart';
import '../entities/patch_failure.dart';
import '../entities/printer.dart';
import '../entities/wifi_network.dart';
import '../entities/remote_control_session.dart';
import '../entities/session.dart';
import '../entities/settings.dart';
import '../entities/software_title.dart';
import '../entities/upgrade_path.dart';
import '../entities/upgrade_script.dart';
import '../entities/vulnerability.dart';
import '../entities/whats_new.dart';
import '../entities/windows_repair_media.dart';

abstract interface class SessionRepository {
  /// Reads `GET /api/session` — the anonymous bootstrap call.
  Future<Session> read();

  /// Hands off to the identity provider by navigating the whole page.
  ///
  /// Not a request: the response is a redirect to the provider's own origin, which a fetch cannot
  /// usefully follow. [returnPath] comes back as the address the browser lands on afterwards.
  void signIn({String? returnPath});

  /// Signs out of the cookie and of the provider, which is also a whole-page round trip.
  void signOut();
}

abstract interface class ServerInfoRepository {
  /// This server build's version, from `GET /api/admin/server`. Gated like every other
  /// browser-driven route, which is why it is not a field on [Session]: that bootstrap call is
  /// anonymous, and a build version should wait until the caller has signed in.
  Future<String> version();
}

abstract interface class WhatsNewRepository {
  /// Every What's new entry this build ships, newest first. From the bundle, not the API.
  Future<List<WhatsNewUpdate>> updates();
}

abstract interface class HostRepository {
  Future<List<HostSummary>> list();

  /// Asks the fleet to remove a host. The agent is told to uninstall itself completely on its
  /// next check-in; the host record survives until it confirms.
  Future<void> requestRemoval(String id);

  /// The full name and email of the person a host is assigned to. **Audited by the server** (it
  /// records who asked and when), so this is called only when an administrator presses Reveal.
  Future<AssignedPerson> assignedPerson(String id);

  /// Deletes the stored name and email of the person a host is assigned to. The only way to remove
  /// them short of removing the host: an import never clears a person it was not sent.
  Future<void> clearAssignedPerson(String id);

  /// Sets department, location or organization on several hosts at once. A null field is kept; an
  /// empty string clears it. Returns how many hosts were changed.
  Future<int> updateProfiles({
    required List<String> hostIds,
    String? organization,
    String? department,
    String? location,
  });

  /// Puts a host in maintenance mode until [until] (null: until somebody ends it). Asking again changes both.
  Future<void> startMaintenance(String id, {DateTime? until, String? reason});

  Future<void> endMaintenance(String id);

  /// Applies imported rows by serial number. Only the fields present in a row are sent and stored.
  Future<HostProfileImportResult> importProfiles(List<HostProfileImportRow> rows);
}

/// The host page's Hardware panel: what a Windows PC is made of (IP-1135). Its own interface rather than a method on
/// [HostRepository], which the Hosts screen and its many test fakes implement and which has no use for it.
abstract interface class HostHardwareRepository {
  Future<HostHardware> forHost(String hostId);
}

/// A server's patch mode and Do now (IP-1130). Apart from [HostRepository] so that the Hosts screen's test doubles need
/// nothing new.
abstract interface class ServerPatchingRepository {
  /// Sets the mode. [window] is sent, and needed, only for [ServerPatchMode.window].
  Future<void> setMode(String hostId, ServerPatchMode mode, {ServerPatchWindow? window});

  /// Do now: the server patches, and restarts if it needs to, at its next check-in.
  Future<void> requestRun(String hostId);
}

abstract interface class RemoteControlRepository {
  /// Opens a session of the given kind. A screen session asks the host's user first; a shell
  /// session asks nobody. Returns at once either way — the answer arrives through [session], which
  /// the screen polls.
  Future<RemoteControlSession> request(String hostId, RemoteControlSessionKind kind);

  /// One session's current state, or null if the server has never heard of it.
  Future<RemoteControlSession?> session(String id);

  /// Hangs up: closes both sockets and stops the agent capturing.
  Future<void> end(String id);

  /// Opens the media channel for a session whose consent has been granted.
  RemoteControlStream openStream(String sessionId);
}

/// The applications another tool patches — `/api/admin/managed-applications`. Every call answers with
/// the whole state.
abstract interface class ManagedApplicationRepository {
  Future<ManagedApplications> read();

  /// Says that [owner] patches each of [names]. An owner not on the list is added to it.
  Future<ManagedApplications> mark({required List<String> names, required String owner});

  Future<ManagedApplications> unmark(String applicationName);

  Future<ManagedApplications> addOwner(String name);

  /// Refused by the server while an application is still managed by [name].
  Future<ManagedApplications> removeOwner(String name);
}

abstract interface class ApplicationRepository {
  Future<ApplicationOverview> overview();

  /// One row's script, for "View script": the overview says only whether a row has one. Null when
  /// the row or its script has gone since the overview was read.
  Future<String?> script({required String applicationName, required String platform});

  /// Tells [hostNames] to run [applicationName]'s upgrade script at their next opportunity, rather
  /// than waiting for their own patching schedule.
  ///
  /// The host list is resolved here rather than server-side because the Applications screen's
  /// filters are client-side — the set the operator is looking at exists only in the browser. See
  /// `RequestForcedPatchRunsCommand`.
  Future<ForcedPatchRunResult> forcePatchRuns({
    required String applicationName,
    required String platform,
    required List<String> hostNames,
  });
}

abstract interface class UpgradePathRepository {
  Future<RunStarted<UpgradePathScanStatus>> startScan();

  Future<UpgradePathScanStatus> scanStatus();

  Future<RunStarted<UpdateCheckStatus>> startUpdateCheck();

  Future<UpdateCheckStatus> updateCheckStatus();

  /// A row per application the last "Find Upgrade Paths" run reported on, with its outcome. Read once
  /// when the run finishes, not polled with the status.
  Future<RunResults> scanResults();

  /// The same for the last "Check for Updates" run.
  Future<RunResults> updateCheckResults();

  /// Re-runs one row's script in its `--update-version` mode, synchronously. No AI call.
  Future<UpdateCheckResult> checkUpdate({required String applicationName, required String platform});

  /// Starts an AI refresh for one application.
  Future<RunStarted<UpgradePathRefreshStatus>> startRefresh({
    required String applicationName,
    String? platform,
    String? instructions,
  });

  Future<UpgradePathRefreshStatus> refreshStatus(String applicationName);

  /// [patchFailureId] asks for a *repair* prompt instead: the same research prompt with a brief
  /// describing that failure and the current script appended, composed server-side. The Failed
  /// Updates screen passes it; the Applications screen does not.
  Future<UpgradePathPrompt> prompt({
    required String applicationName,
    String? platform,
    String? patchFailureId,
  });

  /// Saves an upgrade path directly, without going through the AI.
  ///
  /// Takes the raw JSON body rather than an entity because this route round-trips content an
  /// operator may have edited by hand: fields this client does not model must survive the trip
  /// rather than being silently dropped on the way through.
  Future<UpgradePathResult> save(Map<String, dynamic> body);

  /// Signs whatever script is *already stored* for this row, so an agent will run it.
  ///
  /// Deliberately takes no script content. Signing is the human review the whole trust model rests
  /// on, and a signature that covered text the client just supplied would not be a review of
  /// anything the fleet is going to execute.
  /// [patchFailureId] marks this signature as a *repair* driven from the Failed Updates screen,
  /// which clears the failures that script was causing. Omitted by the Applications screen.
  Future<UpgradePathResult> signScript({
    required String applicationName,
    required String platform,
    required String scriptSha256,
    String? patchFailureId,
  });
}

/// The Failed Updates screen's data — reads `/api/admin/patch-failures`.
abstract interface class PatchFailureRepository {
  Future<List<PatchFailure>> list();

  /// Clears one failure by hand. Everything else closes itself when the host next reports that
  /// application patched successfully.
  Future<void> dismiss(String id);

  /// Re-compares outstanding failures with the last inventory each host sent, closing the ones
  /// that are provably false alarms. Both arguments null means every outstanding failure.
  Future<ReverifyResult> reverify({String? hostId, String? applicationName});

  /// The repair drafted in the background for the script [id] ran, beside that script.
  Future<PatchFailureRepairDraft> repairDraft(String id);

  /// Signs that draft: `POST /api/upgrade-paths/sign-script` with `signCandidate`. [scriptSha256] is
  /// the hash of the draft as shown, and the server refuses (409) if it no longer holds that text.
  Future<UpgradePathResult> signRepairDraft({
    required String applicationName,
    required String platform,
    required String scriptSha256,
    required String patchFailureId,
  });
}

/// The host activity page's data — reads `/api/admin/host-activity`.
abstract interface class HostActivityRepository {
  Future<HostActivity> get(String hostId);

  /// Returns the retention the server stored.
  Future<int> setRetention(int months);
}

/// A Windows host's own Windows Update history — reads `/api/admin/update-history`.
abstract interface class UpdateHistoryRepository {
  Future<UpdateHistory> get(String hostId);
}

/// The Autonomy page's data — reads `/api/admin/autonomy`.
abstract interface class AutonomyRepository {
  Future<Autonomy> get(AutonomyPeriod period, {String? month});

  /// The Coverage panel (IP-1320), `GET /api/admin/autonomy/coverage`: its own request, so a slow Snipe-IT or CrowdStrike read
  /// never holds up the patching figures.
  Future<FleetCoverage> coverage();

  Future<AutonomyDevicesPage> devices(String key, {int skip = 0, int take = 25, String? search});

  Future<KevBacklog> kevBacklog({int days = 60});

  Future<MostExposedDevices> mostExposedDevices({int take = 5});

  /// Which devices run an operating system its vendor no longer fixes, from endoflife.date.
  Future<EndOfLifeReport> endOfLifeReport();

  /// The outstanding exploited CVEs, their ages and a zero-by estimate.
  Future<ExposureReport> exposureReport();

  Future<WindowsUpdateStatus> windowsUpdates();

  /// The same card for the Macs (`macos`) or the Linux machines (`linux`).
  Future<SystemUpdateStatus> systemUpdates(String system);

  /// Sets who is accountable for an exploited CVE, the day it should be fixed by and what protects devices until then.
  Future<void> setCveTreatment(String cveId, {required String owner, DateTime? targetDate, String? interimControl});

  Future<void> clearCveTreatment(String cveId);

  Future<AutonomyPatchNowResult> patchNow(String key, {required int expectedConnected, required bool includeOffline});
}

/// The CrowdStrike repair route (IP-1342): one administrator's click on one PC, and where it is.
abstract interface class FalconRepairRouteRepository {
  Future<FalconRepairStatus> status(String hostId);

  /// Starts a route. Throws the server's own words when it refuses (no CrowdStrike block, a route already open, Falcon not set up).
  Future<FalconRepairRoute> start(String hostId);

  /// Stops the open route on this PC. The server cleans up, and puts CrowdStrike back if it had been removed.
  Future<FalconRepairRoute> cancel(String hostId);

  /// Closes a failed route that can never finish (the PC is gone). CrowdStrike may still be missing from it; the server records who closed it.
  Future<FalconRepairRoute> close(String hostId);

  Future<FalconRepairScopes> scopes();
}

/// One device's report and its collected logs — reads and writes `/api/admin/device-report`.
abstract interface class DeviceReportRepository {
  Future<DeviceReport> get(String hostId, {int days = 7});

  /// The newest collection without its content, or null when there is none (the server answers 204).
  Future<LogCollection?> latestLogs(String hostId);

  /// [freeUpSpace] also asks a Windows agent for its disk clean-up ("Free up space now").
  Future<LogCollection> requestLogs(String hostId, {required int periodDays, required LogDetail detail, bool freeUpSpace = false});

  /// Deletes a collected log, or cancels a request nobody has picked up.
  Future<void> deleteLogs(String hostId, String id);

  Future<LogEntriesPage> entries(
    String hostId,
    String id, {
    LogSeverityFilter severity,
    String? search,
    DateTime? around,
    int aroundMinutes,
    int skip,
    int take,
  });

  Future<Uint8List> downloadLogs(String hostId, String id);

  /// Devices whose name or serial number contains [text], for opening any device's report.
  Future<List<DeviceSearchResult>> search(String text, {int take = 10});
}

/// The Baselines screens — reads and writes `/api/admin/baselines`. Nothing here writes to a
/// device, and nothing reaches one until a person signs a version.
abstract interface class BaselineRepository {
  Future<List<BaselineSummary>> list();

  Future<BaselineDetail> get(String baselineId);

  Future<BaselineHostDetail> host(String baselineId, String hostId);

  /// Every signed-in person the baseline's hosts reported, and their state against each per-person item.
  Future<List<BaselinePersonRow>> people(String baselineId);

  /// Up to 50 distinct installed-application names containing [query], for the assignment picker.
  Future<List<String>> installedApplicationNames(String query);

  /// Creates a baseline from a `{name, items}` body — the shape of `baselines/master-daily.json`.
  Future<void> create(Map<String, dynamic> body);

  /// Adds an unsigned version from an `{items}` body (a `{name, items}` file works too; the name is ignored).
  Future<void> addVersion(String baselineId, Map<String, dynamic> body);

  /// Signs one version. [documentSha256] is the hash of the document text the reviewer was shown.
  Future<void> sign(String versionId, String documentSha256);

  /// Replaces the assignment. [applicationName] adds every Windows host with that application installed
  /// (ignoring case); null or blank for none.
  Future<void> assign(
    String baselineId, {
    required bool allWindowsHosts,
    required List<String> hostNames,
    String? applicationName,
  });
}

/// Settings > Outlook Signatures: `/api/admin/outlook-signature-source`.
abstract interface class OutlookSignatureSourceRepository {
  Future<OutlookSignatureSource> read();

  Future<OutlookSignatureSource> update({
    required bool enabled,
    required String? endpointUrl,
    required String? windowsUsernameSuffix,
  });
}

/// Settings > Asset Register: `/api/admin/asset-register`.
abstract interface class AssetRegisterRepository {
  Future<AssetRegisterSettings> read();

  Future<AssetRegisterSettings> update({
    required bool enabled,
    required String? endpointUrl,
    required String? healthAudience,
    required List<String> healthCallers,
    required List<String> horizonCallers,
    required List<String> kevCallers,
    required List<String> removalCallers,
  });

  /// Pulls now rather than at the next hour. Null when the pull is not enabled.
  Future<AssetRegisterPullResult?> pull();
}

/// Settings > Warranty: `/api/admin/warranty-settings`.
abstract interface class WarrantySettingsRepository {
  Future<WarrantySettings> read();

  Future<WarrantySettings> update(WarrantySettingsUpdate update);
}

/// The editable half of the warranty settings. A blank or null secret keeps the stored one: the form was
/// never given it, so it has nothing to send back unchanged.
class WarrantySettingsUpdate {
  const WarrantySettingsUpdate({
    required this.enabled,
    required this.hpClientId,
    required this.hpClientSecret,
    required this.surfaceTenantId,
    required this.surfaceClientId,
    required this.surfaceClientSecret,
    required this.surfaceSubscriptionKey,
  });

  final bool enabled;
  final String? hpClientId;
  final String? hpClientSecret;
  final String? surfaceTenantId;
  final String? surfaceClientId;
  final String? surfaceClientSecret;
  final String? surfaceSubscriptionKey;
}

/// The Software screen — reads and writes `/api/admin/software`. Every write answers with the whole
/// screen, so each method returns a [SoftwareOverview] rather than leaving the caller to re-read.
///
/// Secret values travel one way only: [setSecret] sends one, and nothing here can read one back.
abstract interface class SoftwareRepository {
  Future<SoftwareOverview> read();

  Future<SoftwareOverview> create(SoftwareTitleDraft draft);

  Future<SoftwareOverview> update(
    String id, {
    required SoftwareMode mode,
    String? detectAs,
    required List<String> secretNames,
    bool waitForPrinters = false,
  });

  /// [excludedHostNames] are hosts an all-hosts assignment leaves out (IP-1179); the server refuses them without
  /// [allHosts].
  Future<SoftwareOverview> assign(
    String id, {
    required bool allHosts,
    required List<String> hostNames,
    required List<String> excludedHostNames,
  });

  Future<SoftwareRunNowResult> runNow(String id);

  /// The Required and Self-service titles for one host's operating system, with where the host stands.
  Future<List<HostSoftwareTitle>> forHost(String hostId);

  /// Installs one title on one host now, through a forced run for that host alone.
  Future<ForcedPatchRunResult> installOnHost(String id, String hostId);

  Future<SoftwareOverview> delete(String id);

  Future<SoftwareOverview> setSecret(String name, String value);

  Future<SoftwareOverview> deleteSecret(String name);

  /// What prohibiting [applicationName] would do on each OS that has it (IP-1265), or why it may not be.
  Future<ProhibitPreview> prohibitPreview(String applicationName);

  /// Makes a Prohibited title for [applicationName] on [operatingSystem], assigned to every end-user host there. Only the
  /// name and the OS are sent; the server decides the source and the package id.
  Future<SoftwareOverview> prohibit(String applicationName, String operatingSystem);
}

abstract interface class AgentPackageRepository {
  Future<ClientsView> view();

  /// Downloads whatever the upstream repository has that this server does not, points it at this
  /// server, and publishes it locally.
  Future<ClientsView> refresh();

  /// The silent PowerShell installer for the published Windows build, for deployment through
  /// CrowdStrike.
  ///
  /// Fetched on demand rather than carried in [view]: the rendered script contains the current
  /// enrollment token, so it should reach the browser when somebody asks to see it and not on
  /// every load of a screen that is mostly about something else.
  Future<WindowsBootstrapScript> windowsBootstrapScript();
}

/// The Clients screen's Windows repair media card: Microsoft's ISO per language, which the Windows
/// agent downloads for an in-place repair install when Windows Update is broken beyond DISM.
abstract interface class WindowsRepairMediaRepository {
  Future<WindowsRepairMediaStatus> status();

  /// Asks the server to mirror one ISO. Asking is the approval: the server signs the hash, build and
  /// language given here, then downloads the ISO and offers it only if its SHA-256 matches. A 400
  /// names the field it refused; a 409 means another download is queued or running.
  Future<WindowsRepairMediaJob> request({
    required String downloadUrl,
    required String sha256,
    required int build,
    required String language,
  });
}

abstract interface class UpgradeScriptRepository {
  Future<UpgradeScriptsView> view();

  Future<UpgradeScriptsView> refresh();

  Future<UpgradeScriptsView> adopt({
    required String applicationName,
    required String platform,
    required String sha256,
    required String signerFingerprint,
  });

  /// Addressed by (bucket, content hash) — what the screen lists — rather than by row.
  Future<UpgradeScriptsView> takeServerScript({
    required String platform,
    required String sha256,
  });
}

/// The AI usage ledger's totals and the monthly budget — `/api/ai-settings/usage` and `/budget`.
abstract interface class AiUsageRepository {
  Future<AiUsage> read();

  Future<AiBudgetSettings> saveBudget(AiBudgetSettings settings);
}

abstract interface class AiAgentSettingsRepository {
  Future<AiAgentSettings> read();

  /// A blank API key means "keep whatever is stored" — the form was never given the real value,
  /// so it has nothing to send back unchanged.
  Future<AiAgentSettings> update(AiAgentSettingsUpdate update);

  Future<List<String>> ollamaModels(String baseUrl);

  Future<GooseCliStatus> gooseCliStatus(String? endpoint);

  /// Takes no endpoint: the Claude Agent SDK runs as a subprocess of the API, and the token the
  /// probe needs is the stored one, which this client has never been given.
  Future<ClaudeAgentSdkStatus> claudeAgentSdkStatus();
}

/// Routed mode's half of the AI Agent screen: connections, per-feature routes, web search and the
/// models.dev catalog.
abstract interface class AiRoutingRepository {
  Future<AiRouting> read();

  Future<AiCatalog> catalog({bool refresh = false});

  Future<AiConnection> saveConnection(AiConnectionDraft draft);

  Future<void> deleteConnection(String id);

  Future<AiConnectionTestResult> testConnection(String id, String model);

  Future<AiFeatureRoute> setRoute(AiFeature feature, String connectionId, String model);

  Future<void> clearRoute(AiFeature feature);

  /// A null [apiKey] keeps the stored key; [clearApiKey] removes it.
  Future<AiAgentSettings> updateWebSearch(
      {required WebSearchBackend backend, required String? apiKey, required bool clearApiKey, required String? baseUrl});
}

/// The editable half of the AI agent settings.
class AiAgentSettingsUpdate {
  const AiAgentSettingsUpdate({
    required this.provider,
    required this.apiKey,
    required this.baseUrl,
    required this.model,
    required this.isEnabled,
  });

  final AiProvider provider;
  final String? apiKey;
  final String? baseUrl;
  final String? model;
  final bool isEnabled;
}

abstract interface class AuthenticationSettingsRepository {
  Future<AuthenticationSettings> read();

  /// [clientSecret] blank means "keep the stored secret". [adminEmails] null leaves the stored list
  /// untouched (`UpdateAuthenticationSettingsCommand`); an empty list clears it, which the server
  /// reads as "every signed-in user".
  Future<AuthenticationSettings> update({
    required AuthProvider provider,
    required String? clientId,
    required String? clientSecret,
    required String? authority,
    required String? tenantId,
    required String? hostedDomain,
    required bool isEnabled,
    required List<String>? adminEmails,
  });
}

/// The administrators list as the Administrators page edits it — `/api/admin/settings/administrators`.
/// Every call answers with the list as it now stands, so the page never has to guess what changed.
abstract interface class AdministratorsRepository {
  Future<List<Administrator>> list();

  /// Adds each address, recorded as added by the signed-in caller (the server decides who that is).
  Future<List<Administrator>> add(List<String> emails);

  /// Takes one address off the list. The server refuses one that would leave a non-empty list
  /// without the caller while sign-in is required.
  Future<List<Administrator>> remove(String email);
}

abstract interface class AuditSettingsRepository {
  Future<AuditSettings> read();

  /// A blank [secret] means "keep the stored one" for the same provider — changing the provider
  /// drops it server-side regardless. [clearSecret] is how one is removed from a provider whose
  /// secret is optional, since blank cannot mean both.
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
  });
}

abstract interface class VantaSettingsRepository {
  Future<VantaSettings> read();

  /// A blank client secret means "keep the stored one"; [clearClientSecret] is how one is removed,
  /// since blank cannot mean both.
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
  });

  Future<VantaSyncStatus> readSyncStatus();

  /// Starts a sync and returns its opening status. The run itself happens in the background — the
  /// screen polls [readSyncStatus] for the outcome.
  Future<VantaSyncStatus> startSync();
}

/// Settings > CrowdStrike: the Falcon API client for known-exploited findings. The secret is write-only.
abstract interface class FalconSettingsRepository {
  Future<FalconSettings> read();

  /// A blank client secret means "keep the stored one"; [clearClientSecret] removes it. A null [apiBaseUrl] keeps the
  /// stored address and an empty one returns it to the default. A null [browserUpdateApps] keeps the choice.
  Future<FalconSettings> update({
    required bool enabled,
    required String? clientId,
    required String? clientSecret,
    required bool clearClientSecret,
    required String? apiBaseUrl,
    required int? graceHours,
    required List<String>? browserUpdateApps,
  });
}

/// Settings > Device Investigation: whether Kintsugi investigates an Unstable device by itself, and the
/// Slack webhook it reports to.
abstract interface class DeviceInvestigationSettingsRepository {
  Future<DeviceInvestigationSettings> read();

  /// A blank [slackWebhookUrl] keeps the stored one; [clearSlackWebhook] is how one is removed.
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
  });

  /// Posts a test message to the saved webhook, or with [cve] to the one for CVE alerts (the main one when no other is saved).
  /// Throws with the server's reason when it was not accepted.
  Future<void> sendTestAlert({bool cve = false});
}

/// The Remediation screen: what to fix first, and who started or finished each task.
abstract interface class RemediationRepository {
  Future<RemediationBoard> read();

  Future<void> setStatus(RemediationTask task, String action);
}

/// Applications with an open CVE that Kintsugi's own patching will not fix, most urgent first.
abstract interface class ExposedApplicationRepository {
  Future<List<ExposedApplication>> read();
}

/// Evidence for review, separate from mapping decisions and remediation.
abstract interface class KevCoverageGapsRepository {
  Future<KevCoverageGaps> read();
}

/// What Kintsugi is doing about one CVE (fixing it, or how to contain it) and Patch now for that CVE. Its own interface,
/// not part of [VulnerabilityRepository]: the detail panel needs only these two calls.
abstract interface class CveRemediationRepository {
  Future<CveRemediation> read(String cveId);

  /// Patch now for every host with a signed update waiting for something this CVE affects. Returns how many runs it raised.
  Future<int> patchNow(String cveId);
}

/// The Vulnerabilities screen and the CPE mapping queue behind it.
abstract interface class VulnerabilityRepository {
  /// Whether the fleet is impacted by one CVE: a yes or no with the evidence. Throws with the server's reason for a bad id.
  Future<CveImpact> readImpact(String cveId);

  /// Every CVE CISA listed lately, each with its yes or no, worst first.
  Future<List<CveImpactListItem>> readImpactList();

  /// One page of the fleet's exposure, filtered and sorted as [query] asks.
  ///
  /// Everything in [VulnerabilityQuery] is applied on the server, including the sort: the page is
  /// cut after it, so ordering in the browser would order the page rather than the set.
  Future<VulnerabilityOverview> readOverview(VulnerabilityQuery query);

  Future<List<CpeMapping>> readMappings();

  /// Candidates from NVD's own CPE dictionary. A weak signal offered to a human rather than
  /// adopted — the live dictionary ranks Slackware Linux first for "slack".
  Future<List<CpeCandidate>> searchCpeDictionary(String keyword);

  /// Accepts a vendor and product. Throws if NVD's dictionary contains no such product: a typo
  /// here silently attributes another product's CVEs to this one.
  Future<void> confirmMapping({required String id, required String vendor, required String product});

  /// Accepts what each of these subjects already proposes, in one request.
  ///
  /// Not a loop over [confirmMapping]: that route re-checks the pair against NVD's dictionary,
  /// which is right for something a reviewer typed and, at five requests per thirty seconds, fatal
  /// for forty ticked rows. The server skips the check for stored suggestions, which were checked
  /// before they were written, and reports what it did not do.
  Future<BulkMappingResult> confirmMappings(List<String> ids);

  Future<void> markMappingNotApplicable({required String id, String? notes});

  Future<void> resetMapping(String id);

  /// Returns several subjects to the queue at once, discarding what each was matched against.
  Future<BulkMappingResult> resetMappings(List<String> ids);

  /// Says a CVE does not affect a product at any version, and removes the findings it produced.
  Future<void> markCveNotAffected({required String cpeMappingId, required String cveId, required String reason});

  /// Withdraws that decision. The findings come back at the next assessment run.
  Future<void> removeCveNotAffected(String id);

  Future<VulnerabilityRunStatus> readRunStatus();

  /// Starts an assessment and returns its opening status. The run happens in the background — the
  /// screen polls [readRunStatus] for the outcome.
  Future<VulnerabilityRunStatus> startRun();

  /// Asks the run in flight to stop, and returns the status that answer came with.
  ///
  /// Safe to call: every stage of a run commits as it goes, so a cancelled run keeps everything it
  /// had already assessed and the queue resumes from there. The status comes back with `running`
  /// still true and `cancelling` set — the run is inside an HTTP call to NVD or OSV and stops when
  /// it notices.
  Future<VulnerabilityRunStatus> cancelRun();
}

abstract interface class VulnerabilitySettingsRepository {
  Future<VulnerabilitySettings> read();

  /// A blank NVD API key means "keep the stored one"; [clearNvdApiKey] is how one is removed,
  /// since blank cannot mean both.
  Future<VulnerabilitySettings> update({
    required bool enabled,
    required String? nvdApiKey,
    required bool clearNvdApiKey,
    required int? syncIntervalHours,
    required int? assessmentsPerRun,
    required int? packagesPerRun,
    required bool? autoSuggestCpes,
    bool? autoConfirmExactCpes,
  });
}

abstract interface class AppearanceSettingsRepository {
  Future<AppearanceSettings> read();

  Future<AppearanceSettings> update(AppearanceSettings settings);
}

abstract interface class GitHubSettingsRepository {
  Future<GitHubSettings> read();

  /// A blank token means "keep the stored one"; the matching `clear` flag is how one is removed,
  /// since blank cannot mean both.
  Future<GitHubSettings> update({
    required String? agentPackageRepository,
    required String? scriptApprovalRepository,
    required String? apiToken,
    required bool clearApiToken,
    required String? scriptApprovalToken,
    required bool clearScriptApprovalToken,
  });

  /// Fetches a manifest for [organization] (blank for the administrator's own account) and
  /// navigates the whole page to GitHub with it — GitHub has the administrator confirm the App
  /// before creating it, so this leaves the app, and comes back through the server's callback.
  Future<void> startGitHubAppSetup({required String? organization, required String? name});

  /// Forgets the connected App; the stored tokens apply again.
  Future<GitHubSettings> disconnectGitHubApp();
}

abstract interface class PatchingPolicySettingsRepository {
  Future<PatchingPolicySettings> read();

  Future<PatchingPolicySettings> update(PatchingPolicySettings settings);
}

abstract interface class RestartPolicySettingsRepository {
  Future<RestartPolicySettings> read();

  Future<RestartPolicySettings> update(RestartPolicySettings settings);
}

/// The known-exploited CVEs (CISA's list and VulnCheck's) that Kintsugi finds open on one device, for its page.
abstract interface class HostExploitedRepository {
  Future<HostExploited> forHost(String hostId);
}

/// The security agent install attempts for one device's page, as the admin API lists them.
abstract interface class SecurityAgentInstallRepository {
  Future<List<SecurityAgentInstall>> forHost(String hostId);
}

/// The Printers screen (`AdminPrintersController`). Every write answers with the whole screen, so each
/// returns a [PrintersOverview] rather than leaving the caller to re-read. The import answers with its
/// own rows instead, because a dry run changes nothing on the screen.
abstract interface class PrinterRepository {
  Future<PrintersOverview> read();

  /// Adds a printer ([id] null) or changes one.
  Future<PrintersOverview> save(String? id, PrinterDraft draft);

  Future<PrintersOverview> delete(String id);

  /// The PCs one printer is served to, with what each last reported.
  Future<List<PrinterHost>> hosts(String printerId);

  /// The printers one PC gets: the host page's Printers panel.
  Future<List<HostPrinter>> forHost(String hostId);

  /// Adds a driver package to the library: the zip as it was chosen, under its own file name, which is
  /// what the NinjaOne import matches `driver_package` against.
  Future<PrintersOverview> uploadDriverPackage(String fileName, Uint8List bytes);

  /// Deletes a driver package. The server refuses (409) while a printer uses it.
  Future<PrintersOverview> deleteDriverPackage(String id);

  /// Replaces HTW's own internet addresses. The server refuses (400), saving none, if one is not an
  /// address or network.
  Future<PrintersOverview> saveOfficeAddresses(List<String> addresses);

  /// Imports NinjaOne's `printer-config.json`, or says what it would do when [dryRun].
  Future<PrinterImportResult> import({required String json, required List<String> hostNames, required bool dryRun});
}

/// Escrowed BitLocker recovery keys (IP-1158). The lists never carry a password; [reveal] is the only call that does.
abstract interface class BitLockerKeyRepository {
  Future<List<BitLockerKey>> forHost(String hostId);

  Future<List<BitLockerKey>> find(String search);

  Future<RevealedBitLockerKey> reveal(String id, String reason);
}

/// Device location (IP-1218): the fleet setting, the map's data, and one host's override.
abstract interface class LocationRepository {
  Future<LocationSettings> readSettings();

  Future<LocationSettings> updateSettings(LocationSettings settings);

  Future<List<LatestHostLocation>> latest();

  Future<List<LocationReading>> history(String hostId, DateTime fromUtc, DateTime toUtc);

  Future<HostLocationSummary> summary(String hostId);

  /// Null for either field means "use the fleet setting".
  Future<HostLocationSummary> setOverride(String hostId, {bool? enabled, int? intervalMinutes});
}

/// The Wi-Fi screen (`AdminWifiNetworksController`). Unlike printers a write does not answer with the whole
/// screen: a save answers with the one network and a delete with nothing, so the bloc re-reads the list.
abstract interface class WifiRepository {
  Future<List<WifiNetwork>> read();

  /// Adds a network ([id] null) or changes one. A blank password on an edit keeps the stored one.
  Future<void> save(String? id, WifiNetworkDraft draft);

  Future<void> delete(String id);

  /// The devices one network is served to, with what each last reported.
  Future<List<WifiNetworkHost>> hosts(String networkId);

  /// The networks one device gets: the host page's Wi-Fi panel.
  Future<List<HostWifi>> forHost(String hostId);
}
