import 'package:flutter/widgets.dart';
import 'package:go_router/go_router.dart';

import '../../domain/entities/enums.dart';
import '../../presentation/applications/applications_screen.dart';
import '../../presentation/applications/failed_updates_screen.dart';
import '../../presentation/applications/managed_elsewhere_screen.dart';
import '../../presentation/applications/repair_drafts_screen.dart';
import '../../presentation/applications/software_screen.dart';
import '../../presentation/clients/clients_screen.dart';
import '../../domain/entities/vulnerability.dart';
import '../../domain/usecases/whats_new_usecases.dart';
import '../../presentation/hosts/hosts_filters.dart';
import '../../presentation/hosts/hosts_screen.dart';
import '../../presentation/autonomy/autonomy_screen.dart';
import '../../presentation/autonomy/device_report_screen.dart';
import '../../presentation/baselines/baseline_host_screen.dart';
import '../../presentation/baselines/baseline_people_screen.dart';
import '../../presentation/baselines/baseline_screen.dart';
import '../../presentation/baselines/baselines_screen.dart';
import '../../presentation/printers/printers_screen.dart';
import '../../presentation/host_activity/host_activity_screen.dart';
import '../../presentation/overview/overview_screen.dart';
import '../../presentation/patch_health/patch_health_screen.dart';
import '../../presentation/remote_control/remote_control_screen.dart';
import '../../presentation/diagnostics/diagnostics_screen.dart';
import '../../presentation/session/session_bloc.dart';
import '../../presentation/session/access_denied_screen.dart';
import '../../presentation/session/sign_in_screen.dart';
import '../../presentation/session/startup_screens.dart';
import '../../presentation/settings/administrators_screen.dart';
import '../../presentation/settings/ai_agent_screen.dart';
import '../../presentation/settings/ai_usage_screen.dart';
import '../../presentation/settings/appearance_screen.dart';
import '../../presentation/settings/asset_register_screen.dart';
import '../../presentation/settings/auditing_screen.dart';
import '../../presentation/settings/authentication_screen.dart';
import '../../presentation/settings/device_investigation_screen.dart';
import '../../presentation/settings/github_screen.dart';
import '../../presentation/settings/outlook_signatures_screen.dart';
import '../../presentation/settings/patching_policy_screen.dart';
import '../../presentation/settings/location_settings_screen.dart';
import '../../presentation/settings/restart_policy_screen.dart';
import '../../presentation/locations/locations_screen.dart';
import '../../presentation/settings/falcon_screen.dart';
import '../../presentation/settings/vanta_screen.dart';
import '../../presentation/shell/app_shell.dart';
import '../../presentation/remediation/remediation_screen.dart';
import '../../presentation/settings/vulnerabilities_screen.dart';
import '../../presentation/settings/snipe_it_screen.dart';
import '../../presentation/settings/warranty_screen.dart';
import '../../presentation/upgrade_scripts/upgrade_scripts_screen.dart';
import '../../presentation/vulnerabilities/cve_mapping_screen.dart';
import '../../presentation/vulnerabilities/cve_reporting_screen.dart';
import '../../presentation/vulnerabilities/exposed_applications_screen.dart';
import '../../presentation/vulnerabilities/vulnerabilities_bloc.dart';
import '../../presentation/vulnerabilities/falcon_summary_screen.dart';
import '../../presentation/whats_new/whats_new_screen.dart';
import '../di/locator.dart';
import '../diagnostics/diagnostics_log.dart';
import '../platform/full_screen.dart';
import '../platform/page_navigator.dart';
import 'bloc_listenable.dart';

/// Every path the UI has. Named constants because the sidebar, the redirects and the deep links
/// from one screen into another all have to agree on them.
abstract final class Routes {
  static const overview = '/overview';
  static const hosts = '/hosts';

  /// The device-location map (IP-1218), beside Hosts. `/locations?host=<id>` opens straight into that host's history.
  static const locations = '/locations';

  static String locationsFor(String hostId) => Uri(path: locations, queryParameters: {'host': hostId}).toString();

  static const patchHealth = '/patch-health';
  static const autonomy = '/autonomy';
  static const remediation = '/remediation';

  /// One device's report, opened from Autonomy's Device health. A real path so a support call can be
  /// sent straight to it, and under `/autonomy` so the sidebar keeps Autonomy highlighted.
  static String deviceReport(String hostId) => '/autonomy/device/${Uri.encodeComponent(hostId)}';

  /// One host's activity: timeline, pending updates and logs. A real path so a support call or a
  /// Patch Health row can link straight to it.
  static String hostActivity(String hostId) => '/hosts/${Uri.encodeComponent(hostId)}/activity';

  /// One host's remote control session. A real path rather than a dialog, so a support call has an
  /// address somebody can be sent, and so leaving it is an ordinary navigation that the screen can
  /// hang the session up on.
  static String remoteControl(String hostId) => '/hosts/${Uri.encodeComponent(hostId)}/remote';

  /// One host's terminal. Its own address rather than a mode of the one above, for the same reason:
  /// a support call is pointed at a link, and "open a shell on this machine" and "watch this
  /// machine's screen" are different things to be sent to.
  static String remoteShell(String hostId) => '/hosts/${Uri.encodeComponent(hostId)}/shell';

  /// Device baselines: the list, one baseline, and one device against it.
  static const baselines = '/baselines';
  static String baseline(String baselineId) => '/baselines/${Uri.encodeComponent(baselineId)}';
  static String baselineHost(String baselineId, String hostId) =>
      '/baselines/${Uri.encodeComponent(baselineId)}/hosts/${Uri.encodeComponent(hostId)}';

  /// Everyone signed in on a baseline's hosts, for a baseline holding a per-person item.
  static String baselinePeople(String baselineId) => '/baselines/${Uri.encodeComponent(baselineId)}/people';

  /// The Applications menu's screens. `/applications` stays the installed-applications view
  /// rather than moving under a new prefix, because the Hosts screen's "N app updates" badge and
  /// every Vanta record's `externalUrl` deep-link into it with `?status=&host=` — see
  /// `VantaResourceBuilder`.
  static const applications = '/applications';

  /// Currently Installed, filtered to one application by name.
  ///
  /// What the diagnostics panel's note lines link to: a run reports "Slack (macOS): the script did
  /// not report a version", and the work that note creates is finding Slack among everything the
  /// fleet has installed. Name only, deliberately, even though the note also carries a platform —
  /// the platform filter is a dropdown whose options are read off the response, so a bucket that
  /// is no longer among them would select nothing behind a blank control. Imprecise beats empty.
  static String applicationsNamed(String name) =>
      '$applications?search=${Uri.encodeQueryComponent(name)}';

  /// The Hosts page with its Health filter already set: where the Autonomy page's rings and its "devices
  /// delayed" tile lead. [healths] are [HostHealthState] labels ("Pending", "Problem").
  static String hostsWithHealth(Iterable<String> healths) =>
      Uri(path: hosts, queryParameters: {'health': healths.join(',')}).toString();

  /// The Hosts page with its search box holding [serial], which lists that one device. The asset
  /// register links here by this exact shape (`/hosts?search=<serial>`), so it is a contract with
  /// something outside this repository: change it and every link from the register opens an unfiltered list.
  static String hostsSearch(String serial) => Uri(path: hosts, queryParameters: {'search': serial}).toString();

  /// One side of the Hosts page's "End-user devices | Servers" switch: `/hosts` for end-user devices, the side
  /// it opens on, and `/hosts?role=servers` for servers (IP-1129). See `hostRoleFromQuery`.
  ///
  /// [keep] is the address's other parameters (`search`, `health`, ...), carried over as they are: only `role` is
  /// set or removed, so the route's key, which leaves `role` out, does not change and the page is not rebuilt.
  static String hostsFor(HostRole role, {Map<String, String> keep = const {}}) {
    final query = {
      for (final e in keep.entries) if (e.key != 'role') e.key: e.value,
      if (role == HostRole.server) 'role': hostRoleServersQuery,
    };
    return Uri(path: hosts, queryParameters: query.isEmpty ? null : query).toString();
  }

  /// The Software screen on one side of its "End-user devices | Servers" switch (IP-1141): `?role=servers` for the
  /// servers' titles, as on the Hosts page ([hostsFor]).
  static String softwareFor(HostRole role) =>
      role == HostRole.server ? '$applicationsSoftware?role=$hostRoleServersQuery' : applicationsSoftware;

  /// The Baselines screen on one side of its switch, the same way as [softwareFor].
  static String baselinesFor(HostRole role) => role == HostRole.server ? '$baselines?role=$hostRoleServersQuery' : baselines;

  /// How many CVE ids one link may carry: they ride in an API request line, which nginx caps at 8 KB.
  static const maxCveLinkIds = 150;

  /// CVE Reporting, listing every CVE (not only the exploited ones) and narrowed to [cve] when given: one CVE id,
  /// or several joined by commas, each matched exactly (CVE-2024-1234 does not also list CVE-2024-12345). Not only
  /// the exploited ones, because a CVE the Autonomy page names may be there for its score alone and would
  /// otherwise be missing from the list it was linked to.
  /// CVE Reporting on its Applications affected or Devices affected tab (`applications` or `devices`).
  static String vulnerabilitiesAffected(String view) =>
      Uri(path: vulnerabilities, queryParameters: {'view': view}).toString();

  static String vulnerabilitiesFor({String? cve}) =>
      Uri(path: vulnerabilities, queryParameters: {'exploited': '0', 'cve': ?cve}).toString();

  static const applicationsFailed = '/applications/failed';

  /// Failed Updates, narrowed to one host: where the Hosts page's "N failed patches" leads.
  static String applicationsFailedOn(String hostname) =>
      Uri(path: applicationsFailed, queryParameters: {'host': hostname}).toString();
  static const applicationsManaged = '/applications/managed';

  /// Every repair drafted for a failing script and not yet signed, one per script.
  static const applicationsRepairDrafts = '/applications/repair-drafts';

  /// Software titles: what to install, offer or remove, and on which hosts.
  static const applicationsSoftware = '/applications/software';
  static const clients = '/clients';

  /// Office printers on Windows PCs, their driver library and the NinjaOne import (IP-1089).
  static const printers = '/printers';

  /// The Vulnerabilities menu's two screens. Top-level rather than under Applications: the
  /// question they answer is about the fleet, not about one application's update state.
  ///
  /// `/vulnerabilities` stays CVE Reporting rather than moving under a new prefix, the same way
  /// `/applications` stayed Currently Installed — it is the address anything already pointing here
  /// points at, and it is what somebody opening the menu came to read.
  static const vulnerabilities = '/vulnerabilities';
  static const vulnerabilitiesMapping = '/vulnerabilities/mapping';

  /// CVE Mapping with its Status and CVEs filters already set (the Autonomy page's "mappings to check" card
  /// links here). Values are [CpeMappingStatus] names and `all`, `with`, `exploited`, `none`; anything else is
  /// ignored by the screen and shows the unfiltered queue.
  static String vulnerabilitiesMappingFor({String? status, String? cves}) {
    final query = [
      if (status != null) 'status=${Uri.encodeQueryComponent(status)}',
      if (cves != null) 'cves=${Uri.encodeQueryComponent(cves)}',
    ].join('&');
    return query.isEmpty ? vulnerabilitiesMapping : '$vulnerabilitiesMapping?$query';
  }
  static const vulnerabilitiesExposed = '/vulnerabilities/exposed';
  static const vulnerabilitiesFalcon = '/vulnerabilities/falcon';

  static const upgradeScripts = '/upgrade-scripts';
  static const diagnostics = '/diagnostics';
  static const whatsNew = '/whats-new';
  static const settingsAdministrators = '/settings/administrators';
  static const settingsAiAgent = '/settings/ai-agent';
  static const settingsAiUsage = '/settings/ai-usage';
  static const settingsAppearance = '/settings/appearance';
  static const settingsAssetRegister = '/settings/asset-register';
  static const settingsAuditing = '/settings/auditing';
  static const settingsAuthentication = '/settings/authentication';
  static const settingsDeviceInvestigation = '/settings/device-investigation';
  static const settingsGitHub = '/settings/github';
  static const settingsLocation = '/settings/location';
  static const settingsOutlookSignatures = '/settings/outlook-signatures';
  static const settingsPatchingPolicy = '/settings/patching-policy';
  static const settingsRestartPolicy = '/settings/restart-policy';
  static const settingsVanta = '/settings/vanta';
  static const settingsFalcon = '/settings/falcon';
  static const settingsVulnerabilities = '/settings/vulnerabilities';
  static const settingsWarranty = '/settings/warranty';
  static const settingsSnipeIt = '/settings/snipe-it';
  static const signIn = '/login';

  /// Signed in, but the account is not on the administrators list.
  static const accessDenied = '/access-denied';
  static const starting = '/starting';

  /// The splash, remembering where the browser was headed. The bootstrap call has not answered when
  /// the page loads, so every address is held on the splash first; without this, whatever was
  /// asked for — a bookmark, a second tab opened on the Diagnostics page — was forgotten by the
  /// time the session was ready and everybody landed on Hosts.
  static String startingThen(String location) => '$starting?from=${Uri.encodeQueryComponent(location)}';
  static const unavailable = '/unavailable';
}

/// The place the splash was asked to return to, or null when it should not be trusted.
///
/// It comes from a query string, so it is held to being an address *inside this app*: a single
/// leading slash, so `//evil.example` and `https://evil.example` — which a router could be talked
/// into treating as somewhere else — are refused, and not one of the gate screens, which would only
/// bounce straight back.
String? _returnLocation(String? from) {
  if (from == null || !from.startsWith('/') || from.startsWith('//') || from.contains('\\')) return null;

  final path = Uri.tryParse(from)?.path;
  if (path == null || path == '/' || path == Routes.starting) return null;
  if (path == Routes.signIn || path == Routes.accessDenied || path == Routes.unavailable) return null;
  return from;
}

/// What "Close Window" does on the remote-control screen, or null when it is not in a popup the
/// Hosts screen opened (see `PageNavigator.openAppRouteInWindow`, which adds `window=1`).
VoidCallback? _closeWindowFor(GoRouterState state) =>
    state.uri.queryParameters['window'] == '1' ? () => locator<PageNavigator>().closeWindow() : null;

/// Builds the router, with the session gate as a redirect.
///
/// These paths are the same ones the Razor pages answered on, deliberately: a bookmark, a link in
/// a runbook, or the Hosts screen's own deep link into `/applications?status=update-available&host=…`
/// all still work. nginx serves `index.html` for any path it does not recognise, which is what
/// makes a real URL possible here rather than a fragment.
GoRouter createRouter(SessionBloc sessionBloc) {
  return GoRouter(
    initialLocation: Routes.autonomy,
    refreshListenable: BlocListenable(sessionBloc.stream),
    redirect: (context, state) {
      final session = sessionBloc.state;
      final path = state.uri.path;

      // The bootstrap call has not answered yet. Nothing can be decided, so hold on the splash
      // rather than guessing — guessing flashes the sign-in screen at a server that has no
      // provider configured, or the app at a visitor who is not allowed in.
      if (session is SessionLoading) {
        return path == Routes.starting ? null : Routes.startingThen(state.uri.toString());
      }

      if (session is SessionUnavailable) {
        return path == Routes.unavailable ? null : Routes.unavailable;
      }

      final ready = session as SessionReady;

      // Nothing saved on the Authentication screen yet. This is the fresh-deploy lockdown that
      // used to be a 302 in Program.cs: there is no way to sign in and no administrator has
      // decided whether sign-in is required, so everything else is closed until one has.
      if (!ready.session.authenticationSettingsSaved) {
        return path == Routes.settingsAuthentication ? null : Routes.settingsAuthentication;
      }

      if (ready.session.authenticationEnabled && !ready.session.signedIn) {
        return path == Routes.signIn ? null : Routes.signIn;
      }

      // Signed in with an account that is not an administrator: every API route would answer 403,
      // so show why rather than a UI full of failed requests.
      if (ready.session.isDenied) {
        return path == Routes.accessDenied ? null : Routes.accessDenied;
      }

      // Signed in and allowed, or sign-in is off. The gate routes are no longer where this browser
      // should be sitting.
      if (path == Routes.starting) {
        // Back to where this page load was headed, if that was somewhere in the app.
        return _returnLocation(state.uri.queryParameters['from']) ?? Routes.autonomy;
      }

      if (path == Routes.signIn || path == Routes.accessDenied || path == Routes.unavailable) {
        return Routes.autonomy;
      }

      return null;
    },
    routes: [
      GoRoute(path: '/', redirect: (_, _) => Routes.autonomy),
      GoRoute(path: Routes.starting, builder: (_, _) => const StartingScreen()),
      GoRoute(path: Routes.unavailable, builder: (_, _) => const ServerUnavailableScreen()),
      GoRoute(path: Routes.signIn, builder: (_, _) => const SignInScreen()),
      GoRoute(path: Routes.accessDenied, builder: (_, _) => const AccessDeniedScreen()),
      // Outside the ShellRoute, so no sidebar: the Hosts screen opens these in a popup window of
      // their own, sized by the administrator, and every pixel of it belongs to the session.
      // `window=1` says it is that popup, so the screen offers "Close Window" — a bookmarked address
      // opened in an ordinary tab cannot be closed by a script and offers "Back to Hosts" instead.
      GoRoute(
        // Nested under the host it controls, so the address says what it is. The hostname rides
        // along as a query parameter purely so the heading can name the host before the first
        // response arrives; the screen works without it.
        path: '/hosts/:hostId/remote',
        builder: (context, state) => RemoteControlScreen(
          // Keyed on the query, which carries the Hosts screen's `opened` stamp: pressing Connect
          // again reuses this window at the same route, and without a new key go_router would keep
          // the old screen and its ended session rather than starting another.
          key: ValueKey(state.uri.query),
          hostId: state.pathParameters['hostId']!,
          hostname: state.uri.queryParameters['hostname'],
          fullScreen: locator<FullScreenController>(),
          onCloseWindow: _closeWindowFor(state),
        ),
      ),
      GoRoute(
        // Beside /remote and deliberately not a query parameter on it: the two open different
        // things, and one of them asks the host's user first.
        path: '/hosts/:hostId/shell',
        builder: (context, state) => RemoteControlScreen(
          // See /remote.
          key: ValueKey(state.uri.query),
          hostId: state.pathParameters['hostId']!,
          kind: RemoteControlSessionKind.shell,
          hostname: state.uri.queryParameters['hostname'],
          fullScreen: locator<FullScreenController>(),
          onCloseWindow: _closeWindowFor(state),
        ),
      ),
      ShellRoute(
        builder: (context, state, child) => AppShell(
          location: state.uri.path,
          // So the sidebar steps aside for the remote-control viewer's full-screen mode. Passed
          // here rather than looked up inside the shell so a widget test can pump it without one.
          fullScreen: locator<FullScreenController>(),
          // Resolved here rather than inside the shell so a widget test can pump one without
          // registering anything — the same arrangement `fullScreen` uses, and for the same
          // reason. The ShellRoute keeps this element across navigations, which is what makes the
          // panel survive them.
          diagnostics: locator<DiagnosticsLog>(),
          // Passed in for the same reason: a test pumping the shell gets no What's new popup.
          whatsNew: locator<GetWhatsNew>(),
          child: child,
        ),
        routes: [
          GoRoute(path: Routes.overview, builder: (_, _) => const OverviewScreen()),
          GoRoute(
            path: Routes.hosts,
            builder: (_, state) => HostsScreen(
              // Keyed on the query, and that is load-bearing for the same reason as on /applications below:
              // `/hosts` → `/hosts?search=X` is the same route, so without a changing key go_router reuses the
              // element, the bloc is never created again and the link changes the address and nothing else.
              // **Except `role`**, which is left out of the key on purpose: the switch writes it into the address
              // as it flips sides, and that must not throw away the bloc (and its search) each time. The screen
              // follows a changed `role` itself instead (`_HostsView.didUpdateWidget`), which is also what the
              // browser's Back button between the two sides needs.
              key: ValueKey(hostsRouteKey(state.uri.queryParameters)),
              initialFilters: hostFiltersFromQuery(state.uri.queryParameters),
              initialSearch: state.uri.queryParameters['search'] ?? '',
              initialRole: hostRoleFromQuery(state.uri.queryParameters),
            ),
          ),
          GoRoute(path: Routes.patchHealth, builder: (_, _) => const PatchHealthScreen()),
          GoRoute(path: Routes.autonomy, builder: (_, _) => const AutonomyScreen()),
          GoRoute(path: Routes.remediation, builder: (_, _) => const RemediationScreen()),
          // Unkeyed, so a change of `role` alone reuses the screen and its bloc; the screen follows the new role itself.
          GoRoute(
            path: Routes.baselines,
            builder: (_, state) => BaselinesScreen(role: hostRoleFromQuery(state.uri.queryParameters)),
          ),
          GoRoute(path: Routes.printers, builder: (_, _) => const PrintersScreen()),
          GoRoute(
            path: '/baselines/:baselineId',
            builder: (context, state) => BaselineScreen(baselineId: state.pathParameters['baselineId']!),
          ),
          GoRoute(
            path: '/baselines/:baselineId/hosts/:hostId',
            builder: (context, state) => BaselineHostScreen(
              baselineId: state.pathParameters['baselineId']!,
              hostId: state.pathParameters['hostId']!,
            ),
          ),
          GoRoute(
            path: '/baselines/:baselineId/people',
            builder: (context, state) => BaselinePeopleScreen(baselineId: state.pathParameters['baselineId']!),
          ),
          GoRoute(
            path: '/autonomy/device/:hostId',
            builder: (context, state) => DeviceReportScreen(
              // Keyed on the host so a link from one report to another is a fresh screen, not the old
              // one holding the previous device's state.
              key: ValueKey(state.pathParameters['hostId']),
              hostId: state.pathParameters['hostId']!,
            ),
          ),
          GoRoute(
            path: '/hosts/:hostId/activity',
            builder: (context, state) => HostActivityScreen(hostId: state.pathParameters['hostId']!),
          ),
          GoRoute(
            path: Routes.applications,
            builder: (context, state) => ApplicationsScreen(
              // Keyed on the query string, and that is load-bearing rather than tidiness. The
              // filters below are read once, when the screen's bloc is created — and a navigation
              // from `/applications` to `/applications?search=Slack` is the *same* route, so
              // without a changing key go_router reuses the element, `create` never runs again and
              // the link silently does nothing. The cost is that such a navigation rebuilds the
              // screen and re-reads the table, which is what it would have done arriving from
              // anywhere else.
              key: ValueKey(state.uri.query),
              // Deep-link filters, as the old page read them off window.location.search: the
              // Hosts screen's "N app updates" badge links straight to a filtered view, and the
              // diagnostics panel's note lines link to one application — see
              // `Routes.applicationsNamed`.
              initialStatusKey: state.uri.queryParameters['status'],
              initialHostName: state.uri.queryParameters['host'],
              initialSearch: state.uri.queryParameters['search'],
            ),
          ),
          GoRoute(
            path: Routes.applicationsFailed,
            builder: (_, state) => FailedUpdatesScreen(initialHostName: state.uri.queryParameters['host']),
          ),
          GoRoute(
            path: Routes.applicationsManaged,
            builder: (_, _) => const ManagedElsewhereScreen(),
          ),
          GoRoute(
            path: Routes.applicationsRepairDrafts,
            builder: (_, _) => const RepairDraftsScreen(),
          ),
          GoRoute(
            path: Routes.applicationsSoftware,
            // Unkeyed for the same reason as Baselines: flipping the switch keeps the loaded list.
            builder: (_, state) => SoftwareScreen(role: hostRoleFromQuery(state.uri.queryParameters)),
          ),
          GoRoute(path: Routes.diagnostics, builder: (_, _) => const DiagnosticsScreen()),
          GoRoute(path: Routes.whatsNew, builder: (_, _) => const WhatsNewScreen()),
          GoRoute(
            path: Routes.locations,
            // Keyed on the host, for the reason /hosts is keyed on its query: `/locations` and `/locations?host=X` are one
            // route, and without a changing key the bloc is not created again and the link changes only the address.
            builder: (_, state) => LocationsScreen(
              key: ValueKey('locations-${state.uri.queryParameters['host']}'),
              initialHostId: state.uri.queryParameters['host'],
            ),
          ),
          GoRoute(path: Routes.clients, builder: (_, _) => const ClientsScreen()),
          GoRoute(path: Routes.upgradeScripts, builder: (_, _) => const UpgradeScriptsScreen()),
          GoRoute(
            path: Routes.settingsAdministrators,
            builder: (_, _) => const AdministratorsScreen(),
          ),
          GoRoute(path: Routes.settingsAiAgent, builder: (_, _) => const AiAgentSettingsScreen()),
          GoRoute(path: Routes.settingsAiUsage, builder: (_, _) => const AiUsageScreen()),
          GoRoute(path: Routes.settingsAppearance, builder: (_, _) => const AppearanceSettingsScreen()),
          GoRoute(path: Routes.settingsAssetRegister, builder: (_, _) => const AssetRegisterSettingsScreen()),
          GoRoute(path: Routes.settingsAuditing, builder: (_, _) => const AuditingSettingsScreen()),
          GoRoute(
            path: Routes.settingsAuthentication,
            builder: (_, _) => const AuthenticationSettingsScreen(),
          ),
          GoRoute(
            path: Routes.settingsGitHub,
            // Both are set only by the server's GitHub App redirects (GitHubAppController), which
            // land the browser back here mid-flow.
            builder: (_, state) => GitHubSettingsScreen(
              appError: state.uri.queryParameters['githubAppError'],
              appInstalled: state.uri.queryParameters['githubApp'] == 'installed',
            ),
          ),
          GoRoute(
            path: Routes.settingsOutlookSignatures,
            builder: (_, _) => const OutlookSignaturesSettingsScreen(),
          ),
          GoRoute(
            path: Routes.settingsPatchingPolicy,
            builder: (_, _) => const PatchingPolicySettingsScreen(),
          ),
          GoRoute(path: Routes.settingsLocation, builder: (_, _) => const LocationSettingsScreen()),
          GoRoute(
            path: Routes.settingsRestartPolicy,
            builder: (_, _) => const RestartPolicySettingsScreen(),
          ),
          GoRoute(path: Routes.settingsVanta, builder: (_, _) => const VantaSettingsScreen()),
          GoRoute(path: Routes.settingsFalcon, builder: (_, _) => const FalconSettingsScreen()),
          GoRoute(
            path: Routes.settingsDeviceInvestigation,
            builder: (_, _) => const DeviceInvestigationSettingsScreen(),
          ),
          GoRoute(
            path: Routes.settingsVulnerabilities,
            builder: (_, _) => const VulnerabilitiesSettingsScreen(),
          ),
          GoRoute(path: Routes.settingsWarranty, builder: (_, _) => const WarrantySettingsScreen()),
          GoRoute(path: Routes.settingsSnipeIt, builder: (_, _) => const SnipeItSettingsScreen()),
          GoRoute(
            path: Routes.vulnerabilities,
            builder: (_, state) => CveReportingScreen(
              key: ValueKey(state.uri.query),
              initialView: state.uri.queryParameters['view'],
              initialQuery: VulnerabilityQuery(
                knownExploitedOnly: state.uri.queryParameters['exploited'] != '0',
                cveSearch: state.uri.queryParameters['cve'] ?? '',
                cveExact: state.uri.queryParameters['cve'] != null,
              ),
            ),
          ),
          GoRoute(
            path: Routes.vulnerabilitiesMapping,
            // Keyed on the query for the reason /applications is: the filters are read once, when the queue's bloc
            // is created, so /vulnerabilities/mapping -> ?status=suggested is the same route and would do nothing.
            builder: (_, state) => CveMappingScreen(
              key: ValueKey(state.uri.query),
              initialFilters: CpeMappingFilters.fromQuery(state.uri.queryParameters),
            ),
          ),
          GoRoute(
            path: Routes.vulnerabilitiesExposed,
            builder: (_, _) => const ExposedApplicationsScreen(),
          ),
          GoRoute(
            path: Routes.vulnerabilitiesFalcon,
            builder: (_, _) => const FalconSummaryScreen(),
          ),
        ],
      ),
    ],
  );
}
