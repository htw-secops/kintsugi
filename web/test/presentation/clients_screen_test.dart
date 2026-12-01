import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/widgets/alert_box.dart';
import 'package:kintsugi_web/core/widgets/buttons.dart';
import 'package:kintsugi_web/core/widgets/kintsugi_table.dart';
import 'package:kintsugi_web/domain/entities/agent_package.dart';
import 'package:kintsugi_web/domain/entities/windows_repair_media.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/client_usecases.dart';
import 'package:kintsugi_web/presentation/clients/clients_screen.dart';

/// The release-notes expander under each Clients row.
///
/// Pumps the real [ClientsScreen] against a fake repository, registered in [locator] the way
/// `injection.dart` registers the real one. What this pins is the surface: that the chevron opens
/// a panel listing every build newer than the row's own, highest first, with each one's notes; that
/// an up-to-date row says so rather than opening onto nothing; and that only one row is open at a
/// time, the way the Applications screen's instructions panel behaves.
void main() {
  late FakeAgentPackageRepository packages;
  final repairMedia = FakeWindowsRepairMediaRepository();

  setUp(() {
    packages = FakeAgentPackageRepository(clientsView());
    repairMedia.current = const WindowsRepairMediaStatus(media: [], job: null);
    locator
      ..registerSingleton(GetClientsView(packages))
      ..registerSingleton(RefreshClients(packages))
      ..registerSingleton(GetWindowsBootstrapScript(packages))
      ..registerSingleton(GetWindowsRepairMedia(repairMedia))
      ..registerSingleton(RequestWindowsRepairMedia(repairMedia));
  });

  tearDown(() => locator.reset());

  final open = find.byTooltip('Release notes for newer builds');
  final close = find.byTooltip('Hide release notes');

  Future<void> pumpScreen(WidgetTester tester, {double height = 900}) async {
    tester.view.physicalSize = Size(1400, height);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);

    await tester.pumpWidget(
      MaterialApp(
        theme: AppTheme.light(),
        home: const Scaffold(body: ClientsScreen()),
      ),
    );
    await tester.pumpAndSettle();
  }

  testWidgets('the repair media card says what an empty list means for the fleet', (tester) async {
    await pumpScreen(tester, height: 2000);

    expect(
      find.text('No repair media yet. PCs that need a repair install will wait until one is added for their language.'),
      findsOneWidget,
    );
    expect(find.widgetWithText(PrimaryButton, 'Mirror ISO'), findsOneWidget);
  });

  testWidgets('a mirrored ISO is listed, and a failed download says so in red with its reason',
      (tester) async {
    repairMedia.current = WindowsRepairMediaStatus(
      media: [
        WindowsRepairMedium(
          fileName: 'windows-26300-en-GB-1a2b3c4d5e6f.iso',
          sha256: '1a2b3c4d5e6f${'0' * 52}',
          sizeBytes: 7340032000,
          build: 26300,
          language: 'en-GB',
          mirroredUtc: DateTime.utc(2026, 12, 1),
          requestedBy: 'Shane Hughes',
        ),
      ],
      job: const WindowsRepairMediaJob(
        build: 26300,
        language: 'en-US',
        requestedBy: 'Shane Hughes',
        state: WindowsRepairMediaJobState.failed,
        error: 'The SHA-256 did not match.',
      ),
    );
    await pumpScreen(tester, height: 2000);

    // Within the table: the Language field's hint is "en-GB" too.
    expect(find.descendant(of: find.byType(KintsugiTable), matching: find.text('en-GB')), findsOneWidget);
    expect(find.text('6.8 GB'), findsOneWidget);
    expect(find.text('1a2b3c4d5e6f'), findsOneWidget);
    expect(find.text('by Shane Hughes'), findsOneWidget);

    final failure = find.text(
      'Mirroring Windows build 26300 (en-US), asked for by Shane Hughes failed. A new request replaces '
      'it. The SHA-256 did not match.',
    );
    expect(failure, findsOneWidget);
    expect(tester.widget<AlertBox>(find.ancestor(of: failure, matching: find.byType(AlertBox))).kind,
        AlertKind.error);
  });

  testWidgets('every row has a collapsed chevron and nothing is expanded until one is pressed', (tester) async {
    await pumpScreen(tester);

    expect(open, findsNWidgets(2));
    expect(close, findsNothing);
    expect(find.text('Seventh.'), findsNothing);
  });

  testWidgets('only the Windows row offers the deployment script', (tester) async {
    // The action belongs on the row it applies to. It sat beside "Refresh clients" in the section
    // header first, and was missed entirely: a reader looking for something to do with the Windows
    // build looks at the Windows build's row, not at the page-level actions.
    packages.current = clientsView(withWindows: true);
    await pumpScreen(tester, height: 1200);

    // widgetWithText, not find.text: the column's own header label renders as "Download" too, so
    // a bare text count would be one higher and would pass for the wrong reason.
    expect(find.widgetWithText(SecondaryButton, 'Download'), findsNWidgets(3));
    expect(find.widgetWithText(SecondaryButton, 'Deploy Script'), findsOneWidget);
  });

  testWidgets('no Windows package published means no deployment script button anywhere',
      (tester) async {
    await pumpScreen(tester);

    expect(find.text('Deploy Script'), findsNothing);
  });

  testWidgets('the deployment script opens in a dialog with its pinned checksum in the title',
      (tester) async {
    // The pin is the whole security property, so it is shown beside the script rather than only
    // buried in the body — a reader should be able to see what is being vouched for.
    packages.current = clientsView(withWindows: true);
    packages.bootstrapScript = const WindowsBootstrapScript(
      script: "\$ExpectedSha256  = 'b' * 64",
      version: '0.7.4',
      sha256: 'bbbb',
      unavailableReason: null,
    );
    await pumpScreen(tester, height: 1200);

    await tester.tap(find.text('Deploy Script'));
    await tester.pumpAndSettle();

    expect(find.textContaining('pins SHA-256 bbbb'), findsOneWidget);
    expect(find.text('Copy to clipboard'), findsOneWidget);
  });

  testWidgets('a package with no upstream checksum says so instead of opening an empty dialog',
      (tester) async {
    // Pumped without the wrapping Scaffold the other tests use, because the reason must reach the
    // reader through the screen's own AlertBox rather than through anything the harness supplies.
    // A transient toast would be the wrong shape for it besides: the remedy is the "Refresh
    // clients" button on the same screen, so the message should stay on screen beside it.
    packages.current = clientsView(withWindows: true);
    tester.view.physicalSize = const Size(1400, 1200);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    // A bare Material, not a Scaffold: the repair media form's text fields need a Material
    // ancestor (AppShell's Scaffold is it in the app), and a Material shows no snack bar.
    await tester.pumpWidget(
      MaterialApp(theme: AppTheme.light(), home: const Material(child: ClientsScreen())),
    );
    await tester.pumpAndSettle();

    await tester.tap(find.text('Deploy Script'));
    await tester.pumpAndSettle();

    expect(find.text('No upstream checksum has been recorded for this package.'), findsOneWidget);
    expect(find.text('Copy to clipboard'), findsNothing);
  });

  testWidgets('expanding a row behind upstream lists each newer build, highest first, with its notes',
      (tester) async {
    await pumpScreen(tester);

    // The macOS row is first in the table, as it is in the view.
    await tester.tap(open.first);
    await tester.pumpAndSettle();

    expect(close, findsOneWidget);
    expect(find.text('v0.7.0'), findsOneWidget);
    expect(find.text('v0.6.0'), findsOneWidget);
    expect(find.text('Seventh.'), findsOneWidget);
    expect(find.text('No release notes were written for this build.'), findsOneWidget);
    // The published build's own notes are the Notes column's job, not the panel's.
    expect(find.text('v0.5.0'), findsNothing);

    // Highest first: the newest build is what a refresh publishes, so it is read first.
    expect(tester.getTopLeft(find.text('v0.7.0')).dy, lessThan(tester.getTopLeft(find.text('v0.6.0')).dy));

    await tester.tap(close);
    await tester.pumpAndSettle();
    expect(find.text('Seventh.'), findsNothing);
  });

  testWidgets('an up-to-date row says so rather than opening onto an empty panel', (tester) async {
    await pumpScreen(tester);

    await tester.tap(open.last);
    await tester.pumpAndSettle();

    expect(find.text('v0.5.0 is the newest linux build in hobleyd/kintsugi.'), findsOneWidget);
  });

  testWidgets('opening a second row closes the first', (tester) async {
    await pumpScreen(tester);

    await tester.tap(open.first);
    await tester.pumpAndSettle();
    expect(find.text('Seventh.'), findsOneWidget);

    // The still-collapsed chevron is the other row's.
    await tester.tap(open);
    await tester.pumpAndSettle();

    expect(find.text('Seventh.'), findsNothing);
    expect(find.text('v0.5.0 is the newest linux build in hobleyd/kintsugi.'), findsOneWidget);
    expect(close, findsOneWidget);
  });

  testWidgets('an unreachable upstream is explained in the panel, not shown as no notes', (tester) async {
    packages.current = clientsView(
      sourceStatus: const AgentPackageSourceStatus(
        sourceDescription: 'hobleyd/kintsugi',
        platforms: [],
        unavailableReason: 'rate limited',
      ),
    );
    await pumpScreen(tester);

    await tester.tap(open.first);
    await tester.pumpAndSettle();

    expect(
      find.text('Could not check hobleyd/kintsugi for builds newer than v0.5.0: rate limited'),
      findsOneWidget,
    );
  });
}

ClientsView clientsView({AgentPackageSourceStatus? sourceStatus, bool withWindows = false}) =>
    ClientsView(
      packages: [
        package('macos'),
        package('linux'),
        if (withWindows) package('windows'),
      ],
      sourceStatus: sourceStatus ??
          const AgentPackageSourceStatus(
            sourceDescription: 'hobleyd/kintsugi',
            platforms: [
              AgentPackageSourceRow(
                platform: 'macos',
                availableVersion: '0.7.0',
                publishedVersion: '0.5.0',
                isNewer: true,
                newerReleases: [
                  AgentPackageReleaseNotes(version: '0.7.0', releaseNotes: 'Seventh.'),
                  AgentPackageReleaseNotes(version: '0.6.0', releaseNotes: null),
                ],
              ),
              AgentPackageSourceRow(
                platform: 'linux',
                availableVersion: '0.5.0',
                publishedVersion: '0.5.0',
                isNewer: false,
                newerReleases: [],
              ),
            ],
            unavailableReason: null,
          ),
      agentApiBaseUrl: 'https://kintsugi.example.com:8443',
      agentApiBaseUrlIsDerived: false,
      requestBaseUrl: 'https://kintsugi.example.com:8443',
      importResults: const [],
      refreshError: null,
    );

AgentPackage package(String platform) => AgentPackage(
      platform: platform,
      version: '0.5.0',
      fileName: 'kintsugi-agent-$platform-0.5.0.tar.gz',
      fileSizeBytes: 4 * 1024 * 1024,
      sha256: 'a' * 64,
      releaseNotes: 'Published notes.',
      publishedUtc: DateTime.utc(2026, 9, 1),
    );

class FakeAgentPackageRepository implements AgentPackageRepository {
  FakeAgentPackageRepository(this.current, {this.bootstrapScript});

  ClientsView current;

  /// What the Windows deployment script button is handed. Defaults to the state a server that has
  /// not recorded an upstream checksum yet is in — the reason, and no script.
  WindowsBootstrapScript? bootstrapScript;

  @override
  Future<ClientsView> view() async => current;

  @override
  Future<ClientsView> refresh() async => current;

  @override
  Future<WindowsBootstrapScript> windowsBootstrapScript() async =>
      bootstrapScript ??
      const WindowsBootstrapScript(
        script: null,
        version: '0.5.0',
        sha256: null,
        unavailableReason: 'No upstream checksum has been recorded for this package.',
      );
}

class FakeWindowsRepairMediaRepository implements WindowsRepairMediaRepository {
  WindowsRepairMediaStatus current = const WindowsRepairMediaStatus(media: [], job: null);

  @override
  Future<WindowsRepairMediaStatus> status() async => current;

  @override
  Future<WindowsRepairMediaJob> request({
    required String downloadUrl,
    required String sha256,
    required int build,
    required String language,
  }) =>
      throw UnimplementedError();
}
