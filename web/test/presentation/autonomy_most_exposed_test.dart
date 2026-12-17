import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/domain/entities/autonomy.dart';
import 'package:kintsugi_web/domain/entities/exposed_application.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_most_exposed.dart';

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
      'devices': [
        {'hostId': 'h1', 'hostname': 'pc-1', 'exploitedCveCount': 3},
      ],
      'totalDevices': 1,
    });
    expect(devices.devices, const [ExposedDevice(hostId: 'h1', hostname: 'pc-1', exploitedCveCount: 3)]);
    expect(devices.totalDevices, 1);
  });
}

KevBacklogPoint _point(DateTime d, int open) => KevBacklogPoint(
      dateUtc: d, devicesOpen: open, withinTarget: open, overdue: 0, dueWithin7Days: 0, overdueNotSeen7Days: 0, topCveId: null, topCveDevices: 0);

void dailyTests() {
  test('the daily line says when it was recorded and how the number changed', () {
    final today = _point(DateTime.utc(2026, 12, 17), 5);
    expect(
      dailyCheckLine(KevBacklog(series: [_point(DateTime.utc(2026, 12, 16), 3)], today: today, target: '')),
      'Checked every day. 2026-12-17: 5 devices have an exploited CVE open, 2 more than on 2026-12-16.',
    );
    expect(dailyCheckLine(KevBacklog(series: [_point(DateTime.utc(2026, 12, 16), 5)], today: today, target: '')), endsWith('the same as 2026-12-16.'));
    expect(dailyCheckLine(KevBacklog(series: const [], today: _point(DateTime.utc(2026, 12, 17), 1), target: '')),
        'Checked every day. 2026-12-17: 1 device has an exploited CVE open. The change shows from tomorrow.');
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
      'devices': [
        {'hostId': 'h1', 'hostname': 'pc-1', 'exploitedCveCount': 3},
      ],
      'totalDevices': 812,
    });
    expect(devices.devices.length, 1);
    expect(devices.totalDevices, 812);
  });

  test('an answer with no total counts the list', () {
    final devices = exposedDevicesFromJson({
      'devices': [
        {'hostId': 'h1', 'hostname': 'pc-1', 'exploitedCveCount': 3},
      ],
    });
    expect(devices.totalDevices, 1);
  });
}
