import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/domain/entities/autonomy.dart';
import 'package:kintsugi_web/domain/entities/exposed_application.dart';
import 'package:kintsugi_web/domain/entities/kev_coverage.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_most_exposed.dart';

import '../support/kev_coverage.dart';

Map<String, dynamic> _window() {
  final now = DateTime.now().toUtc();
  return {
    'basis': 'kintsugi-detection-48h-v1',
    'syncedAtUtc': now.toIso8601String(),
    'validUntilUtc': now.add(const Duration(minutes: 15)).toIso8601String(),
  };
}

ExposedApplication _app(String name, int cves, {String? worst = 'CVE-2026-0001'}) => ExposedApplication(
      applicationName: name,
      route: ExposureRoute.notResearched,
      owner: null,
      ownerIsAuto: false,
      criticality: ExposureCriticality.critical,
      worstCvssScore: 9.8,
      worstCveId: worst,
      cveCount: cves,
      knownExploited: true,
      knownRansomwareUse: false,
      hostCount: 4,
    );

void main() {
  dailyTests();

  Future<List<String>> pump(
    WidgetTester tester, {
    List<ExposedApplication>? apps,
    List<ExposedDevice>? devices,
  }) async {
    final opened = <String>[];
    await tester.pumpWidget(
      MaterialApp(
        theme: AppTheme.light(),
        home: Scaffold(body: SingleChildScrollView(child: MostExposedCard(applications: apps, devices: devices, onOpen: opened.add))),
      ),
    );
    return opened;
  }

  testWidgets('shows only the five worst of each list, with their numbers', (tester) async {
    await pump(
      tester,
      apps: [for (var i = 1; i <= 7; i++) _app('App $i', 10 - i)],
      devices: [for (var i = 1; i <= 6; i++) ExposedDevice(hostId: 'h$i', hostname: 'pc-$i', exploitedCveCount: 9 - i)],
    );
    expect(find.text('App 5'), findsOneWidget);
    expect(find.text('App 6'), findsNothing);
    expect(find.text('pc-5'), findsOneWidget);
    expect(find.text('pc-6'), findsNothing);
    expect(find.text('9 CVEs'), findsOneWidget);
    expect(find.text('8 exploited CVEs'), findsOneWidget);
  });

  testWidgets('a name opens the screen with all of them, in a new tab', (tester) async {
    final opened = await pump(
      tester,
      apps: [_app('Chrome', 3)],
      devices: const [ExposedDevice(hostId: 'h1', hostname: 'pc-1', exploitedCveCount: 2)],
    );
    await tester.tap(find.byKey(const Key('most-exposed-Chrome')));
    await tester.tap(find.byKey(const Key('most-exposed-pc-1')));
    expect(opened, ['/vulnerabilities?exploited=0&cve=CVE-2026-0001', '/autonomy/device/h1']);
  });

  testWidgets('says so when a list is empty, and leaves out a list that failed to load', (tester) async {
    await pump(tester, apps: const [], devices: null);
    expect(find.text('No application has an open CVE.'), findsOneWidget);
    expect(find.text('Devices'), findsNothing);
  });

  test('reads the devices response', () {
    final devices = exposedDevicesFromJson({
      ..._window(),
      'devices': [
        {'hostId': 'h1', 'hostname': 'pc-1', 'exploitedCveCount': 3},
      ],
      'totalDevices': 1,
    });
    expect(devices.devices, const [ExposedDevice(hostId: 'h1', hostname: 'pc-1', exploitedCveCount: 3)]);
    expect(devices.totalDevices, 1);
  });
}

KevBacklogPoint _point(DateTime d, int open, {KevCoverage? coverage}) => KevBacklogPoint(
      coverage: coverage,
      dateUtc: d, devicesOpen: open, withinTarget: open, overdue: 0, dueWithin24Hours: 0, overdueNotSeen7Days: 0, topCveId: null, topCveDevices: 0);

void dailyTests() {
  test('the daily line compares consecutive complete readings with the same assessment', () {
    final today = _point(DateTime.utc(2026, 12, 17), 5, coverage: completeCoverage);
    expect(
      dailyCheckLine(KevBacklog(series: [_point(DateTime.utc(2026, 12, 16), 3, coverage: completeCoverage)], today: today, target: '')),
      '2026-12-17 · Open KEVs detected on 5 devices. 2 more than yesterday.',
    );
    expect(dailyCheckLine(KevBacklog(series: [_point(DateTime.utc(2026, 12, 16), 5, coverage: completeCoverage)], today: today, target: '')),
        endsWith('Unchanged since yesterday.'));
    expect(dailyCheckLine(KevBacklog(series: const [], today: _point(DateTime.utc(2026, 12, 17), 1), target: '')),
        '2026-12-17 · Open KEVs detected on 1 device. KEV coverage unknown.');
  });

  test('a gap, earlier method or partial assessment cannot suggest improvement', () {
    final today = _point(DateTime.utc(2026, 12, 17), 0, coverage: completeCoverage);
    for (final previous in [
      _point(DateTime.utc(2026, 12, 15), 4, coverage: completeCoverage),
      _point(DateTime.utc(2026, 12, 16), 4, coverage: previousCoverage),
      _point(DateTime.utc(2026, 12, 16), 4, coverage: partialCoverage),
      _point(DateTime.utc(2026, 12, 16), 4),
    ]) {
      final line = dailyCheckLine(KevBacklog(series: [previous], today: today, target: ''));
      expect(line, '2026-12-17 · Open KEVs detected on 0 devices.');
    }
    final partial = KevBacklog(
      today: _point(DateTime.utc(2026, 12, 17), 0, coverage: partialCoverage),
      series: [_point(DateTime.utc(2026, 12, 16), 4, coverage: completeCoverage)],
      target: '',
    );
    expect(dailyCheckLine(partial), '2026-12-17 · Open KEVs detected on 0 devices. Partial KEV coverage.');
  });

  testWidgets('an application has an Installed link to Currently Installed on its name', (tester) async {
    final opened = <String>[];
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: Scaffold(body: MostExposedCard(applications: [_app('Google Chrome', 3)], devices: const [], onOpen: opened.add)),
    ));
    await tester.tap(find.byKey(const Key('most-exposed-installed-Google Chrome')));
    expect(opened, ['/applications?search=Google+Chrome']);
  });

  test('keeps the total when the server cut the list', () {
    final devices = exposedDevicesFromJson({
      ..._window(),
      'devices': [
        {'hostId': 'h1', 'hostname': 'pc-1', 'exploitedCveCount': 3},
      ],
      'totalDevices': 812,
    });
    expect(devices.devices.length, 1);
    expect(devices.totalDevices, 812);
  });

  test('only a complete native reading can certify an empty list', () {
    final empty = {..._window(), 'devices': [], 'totalDevices': 0};
    expect(exposedDevicesFromJson(empty).totalDevices, 0);
    for (final data in [
      {...empty}..remove('basis'),
      {...empty}..remove('totalDevices'),
      {...empty}..remove('devices'),
      {...empty, 'totalDevices': 4},
      {...empty, 'syncedAtUtc': '2000-01-01T00:00:00Z', 'validUntilUtc': '2000-01-01T00:15:00Z'},
    ]) {
      expect(() => exposedDevicesFromJson(data), throwsA(isA<ApiException>()));
    }
  });

  test('missing or mismatched device rows cannot turn a positive point into an empty list', () {
    final point = {..._window(), 'today': {'dateUtc': '2026-12-18T00:00:00Z', 'devicesOpen': 1,
        'overdue': 0, 'withinTarget': 1, 'dueWithin24Hours': 0}};
    expect(kevBacklogFromJson(point).topDevices, isNull);
    expect(kevBacklogFromJson({...point, 'topDevices': []}).topDevices, isNull);
    final reading = kevBacklogFromJson({...point, 'topDevices': [
      {'hostId': 'h1', 'hostname': 'pc-1', 'exploitedCveCount': 3},
    ]});
    expect(reading.topDevices!.single.hostname, 'pc-1');
    expect(dailyCheckLine(const KevBacklog(series: [], today: null, target: '')), contains('Waiting'));
  });
}
