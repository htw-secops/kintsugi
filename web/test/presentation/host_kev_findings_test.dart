import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/kev_findings_mapper.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/domain/entities/kev_findings.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/host_usecases.dart';
import 'package:kintsugi_web/presentation/hosts/host_details_panel.dart';

class _Repo implements KevFindingRepository {
  _Repo(this.result);
  final HostKevFindings result;

  @override
  Future<HostKevFindings> forHost(String hostId) async => result;
}

class _Fails implements KevFindingRepository {
  @override
  Future<HostKevFindings> forHost(String hostId) => Future.error(StateError('down'));
}

Future<void> _open(WidgetTester tester) async {
  tester.view.physicalSize = const Size(900, 2400);
  tester.view.devicePixelRatio = 1;
  addTearDown(tester.view.reset);
  const host = HostSummary(
    id: 'h1',
    hostname: 'laptop-01',
    serialNumber: 'SER-1',
    operatingSystem: 'Windows 11',
    ipAddress: null,
    status: HostStatus.online,
    lastSeenUtc: null,
    agentVersion: null,
    operatingSystemUpdateAvailable: null,
    operatingSystemLatestVersion: null,
    appUpdatesAvailableCount: 0,
    unpatchedCveCount: 0,
    patchedCveCount: 0,
    removalRequested: false,
  );
  await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: HostDetailsPanel(host: host))));
  await tester.pumpAndSettle();
}

void main() {
  tearDown(() => locator.reset());

  test('the mapper reads the server wire format', () {
    final data = hostKevFindingsFromJson({
      'open': [
        {'source': 'crowdstrike_falcon', 'cve': 'CVE-2026-0001', 'kb': 'KB5132061', 'mismatch': true},
      ],
      'staleDuplicates': [
        {'source': 'crowdstrike_falcon', 'cve': 'CVE-2026-0002'},
      ],
      'falconMismatch': true,
      'graceHours': 48,
      'falconSynced': false,
    });
    expect(data.falconSynced, isFalse);
    expect(data.open.single.kb, 'KB5132061');
    expect(data.open.single.mismatch, isTrue);
    expect(data.staleDuplicates, hasLength(1));
    expect(data.falconMismatch, isTrue);
  });

  testWidgets('shows the open KEV, the fixing KB and the mismatch status', (tester) async {
    locator.registerSingleton(GetHostKevFindings(_Repo(const HostKevFindings(
      open: [KevFinding(source: 'crowdstrike_falcon', cve: 'CVE-2026-0001', kb: 'KB5132061', mismatch: true)],
      staleDuplicates: [KevFinding(source: 'crowdstrike_falcon', cve: 'CVE-2026-0002')],
      falconMismatch: true,
    ))));
    await _open(tester);

    expect(find.text('KNOWN-EXPLOITED VULNERABILITIES'), findsOneWidget);
    expect(find.text('FALCON_MISMATCH'), findsOneWidget);
    expect(find.text('CVE-2026-0001'), findsOneWidget);
    expect(find.text('Fixed by KB5132061'), findsOneWidget);
    expect(find.textContaining('1 more on an old CrowdStrike record'), findsOneWidget);
  });

  testWidgets('says so when there is nothing open, and never shows a mismatch', (tester) async {
    locator.registerSingleton(GetHostKevFindings(_Repo(const HostKevFindings())));
    await _open(tester);

    expect(find.textContaining('reports no open known-exploited'), findsOneWidget);
    expect(find.text('FALCON_MISMATCH'), findsNothing);
  });

  testWidgets('does not say CrowdStrike reports nothing when Falcon is not set up or its last sync failed', (tester) async {
    locator.registerSingleton(GetHostKevFindings(_Repo(const HostKevFindings(falconSynced: false))));
    await _open(tester);

    expect(find.textContaining('reports no open known-exploited'), findsNothing);
    expect(find.textContaining('Nothing is known yet'), findsOneWidget);
  });

  testWidgets('a failed load is a quiet line, not a crash', (tester) async {
    locator.registerSingleton(GetHostKevFindings(_Fails()));
    await _open(tester);

    expect(find.textContaining('Could not load the CrowdStrike findings'), findsOneWidget);
  });

  testWidgets('shows no section at all when the source is not wired in', (tester) async {
    await _open(tester);

    expect(find.text('KNOWN-EXPLOITED VULNERABILITIES'), findsNothing);
  });
}
