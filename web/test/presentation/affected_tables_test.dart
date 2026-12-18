import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/autonomy.dart';
import 'package:kintsugi_web/domain/entities/exposed_application.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/affected_tables.dart';

import '../support/kev_coverage.dart';

const _chrome = ExposedApplication(
  applicationName: 'Google Chrome',
  route: ExposureRoute.managedElsewhere,
  owner: 'NinjaOne',
  ownerIsAuto: false,
  criticality: ExposureCriticality.critical,
  worstCvssScore: 9.8,
  worstCveId: 'CVE-2026-2441',
  cveCount: 14,
  knownExploited: true,
  knownRansomwareUse: false,
  hostCount: 6,
);

void main() {
  test('the copied lists are plain tab-separated text with a header', () {
    expect(
      affectedApplicationsText([_chrome]),
      'Application\tWorst CVE\tCVSS\tCVEs\tExploited\tDevices\nGoogle Chrome\tCVE-2026-2441\t9.8\t14\tyes\t6',
    );
    expect(
      affectedDevicesText(const [ExposedDevice(hostId: 'h1', hostname: 'pc-1', exploitedCveCount: 3)]),
      'Device\tExploited CVEs\npc-1\t3',
    );
  });

  testWidgets('the applications table shows each application with its numbers and who fixes it', (tester) async {
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: const Scaffold(body: SingleChildScrollView(child: AffectedApplicationsTable(applications: [_chrome]))),
    ));
    expect(find.text('Google Chrome'), findsOneWidget);
    expect(find.text('CVE-2026-2441'), findsOneWidget);
    expect(find.text('14'), findsOneWidget);
    expect(find.text('6'), findsOneWidget);
    expect(find.text('Managed elsewhere: NinjaOne'), findsOneWidget);
    expect(find.byKey(const Key('copy-applications')), findsOneWidget);
  });

  testWidgets('an empty devices tab qualifies unknown and partial readings', (tester) async {
    await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: AffectedDevicesTable(devices: [], total: 0))));
    expect(find.text('No open KEVs detected. KEV coverage unknown.'), findsOneWidget);
    await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: Scaffold(body: AffectedDevicesTable(devices: const [], total: 0, coverage: partialCoverage))));
    expect(find.text('No open KEVs detected. Partial KEV coverage.'), findsOneWidget);
  });

  testWidgets('a devices list the server cut says how many there are, and what Copy list holds', (tester) async {
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: const Scaffold(
        body: AffectedDevicesTable(
          devices: [
            ExposedDevice(hostId: 'h1', hostname: 'pc-1', exploitedCveCount: 3),
            ExposedDevice(hostId: 'h2', hostname: 'pc-2', exploitedCveCount: 2),
          ],
          total: 7,
        ),
      ),
    ));
    expect(find.textContaining('The first 2 of 7 devices'), findsOneWidget);
    expect(find.textContaining('devices with open KEVs detected'), findsOneWidget);
  });

  testWidgets('a full list describes only the current detections', (tester) async {
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: const Scaffold(
        body: AffectedDevicesTable(devices: [ExposedDevice(hostId: 'h1', hostname: 'pc-1', exploitedCveCount: 3)], total: 1),
      ),
    ));
    expect(find.textContaining('Devices with open KEVs detected'), findsOneWidget);
  });
}
