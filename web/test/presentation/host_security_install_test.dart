import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/security_agent_install_mapper.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/domain/entities/security_agent_install.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/host_usecases.dart';
import 'package:kintsugi_web/presentation/hosts/host_details_panel.dart';

class _Repo implements SecurityAgentInstallRepository {
  _Repo(this.result);
  final List<SecurityAgentInstall> result;

  @override
  Future<List<SecurityAgentInstall>> forHost(String hostId) async => result;
}

SecurityAgentInstall _job(
  String status, {
  String? reason,
  String? error,
  bool flagged = false,
  int attempts = 1,
}) => SecurityAgentInstall(
  id: 'j-$status',
  provider: 'crowdstrike_falcon',
  version: '7.18.17106',
  status: status,
  reason: reason,
  error: error,
  attempts: attempts,
  flaggedForIt: flagged,
);

Future<void> _open(WidgetTester tester, List<SecurityAgentInstall> jobs) async {
  locator.registerSingleton(GetHostSecurityAgentInstalls(_Repo(jobs)));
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
  await tester.pumpWidget(
    MaterialApp(
      theme: AppTheme.light(),
      home: const Scaffold(body: HostDetailsPanel(host: host)),
    ),
  );
  await tester.pumpAndSettle();
}

void main() {
  tearDown(() => locator.reset());

  test('the mapper reads the server wire format', () {
    final job = securityAgentInstallFromJson({
      'id': 'g1',
      'provider': 'crowdstrike_falcon',
      'version': '7.18.17106',
      'status': 'failed',
      'reason': 'low_disk',
      'error': null,
      'attempts': 2,
      'flaggedForIt': true,
      'createdAtUtc': '2026-11-30T10:00:00Z',
      'lastStartedUtc': null,
      'restartRequired': false,
    });
    expect(job.reason, 'low_disk');
    expect(job.attempts, 2);
    expect(job.flaggedForIt, isTrue);
    expect(job.createdAtUtc, isNotNull);
  });

  testWidgets('shows nothing when there are no attempts', (tester) async {
    await _open(tester, const []);

    expect(find.text('SECURITY AGENT INSTALL'), findsNothing);
  });

  testWidgets('shows a verified row', (tester) async {
    await _open(tester, [_job('verified')]);

    expect(find.text('SECURITY AGENT INSTALL'), findsOneWidget);
    expect(find.text('Installed and confirmed'), findsOneWidget);
    expect(find.text('crowdstrike_falcon 7.18.17106'), findsOneWidget);
    expect(find.text('NEEDS IT ATTENTION'), findsNothing);
  });

  testWidgets('shows a flagged failed row with its reason', (tester) async {
    await _open(tester, [
      _job(
        'failed',
        reason: 'low_disk',
        error: 'disk full',
        flagged: true,
        attempts: 3,
      ),
    ]);

    expect(find.text('Install failed'), findsOneWidget);
    expect(find.text('Not enough free disk space.'), findsOneWidget);
    expect(find.text('Attempts: 3'), findsOneWidget);
    expect(find.text('NEEDS IT ATTENTION'), findsOneWidget);
    expect(find.text('disk full'), findsOneWidget);
  });

  testWidgets('explains sensor_stopped and shows an unknown reason as it is', (
    tester,
  ) async {
    await _open(tester, [
      _job('failed', reason: 'sensor_stopped'),
      _job('queued', reason: 'odd_word'),
    ]);

    expect(find.text('The CrowdStrike sensor is stopped.'), findsOneWidget);
    expect(find.text('odd_word'), findsOneWidget);
  });
}
