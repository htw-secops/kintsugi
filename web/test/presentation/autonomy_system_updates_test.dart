import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_report.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_system_updates.dart';

Map<String, dynamic> _json(String system) => {
      'system': system,
      'onlineDevices': 40,
      'current': 31,
      'updateFailed': 1,
      'updatedLast24Hours': 5,
      'dueSoon': 4,
      'behind': 3,
      'restartPending': 1,
      'cannotTell': 0,
      'offlineBehind': 2,
      'graceHours': 24,
      'devicesTotal': 2,
      'devices': [
        {'hostId': 'h1', 'hostname': 'mac-one', 'online': true, 'state': 'behind', 'reason': 'An update has been waiting for 30 hours.', 'daysBehind': 1, 'nextStep': 'Past the first 24 hours. Patch now.'},
        {'hostId': 'h2', 'hostname': 'mac-two', 'online': false, 'state': 'due-soon', 'reason': 'inside the first 24 hours', 'nextStep': 'Offline. It cannot update until it connects.'},
      ],
    };

void main() {
  test('the mapper reads the counts, the grace hours and the rows, and an absent list is empty', () {
    final s = systemUpdateStatusFromJson(_json('macOS'));

    expect(s.system, 'macOS');
    expect(s.onlineDevices, 40);
    expect(s.behind, 3);
    expect(s.graceHours, 24);
    expect(s.devices.map((d) => d.hostname), ['mac-one', 'mac-two']);
    expect(s.devices.first.daysBehind, 1);
    expect(s.devices.last.daysBehind, isNull);
    expect(systemUpdateStatusFromJson({}).devices, isEmpty);
    expect(systemUpdateStatusFromJson({}).isEmpty, isTrue);
  });

  testWidgets('the card names its system, shows the numbers and lists the devices on demand', (tester) async {
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: Scaffold(body: SingleChildScrollView(child: SystemUpdatesCard(status: systemUpdateStatusFromJson(_json('Linux'))))),
    ));

    expect(find.text('LINUX UPDATES RIGHT NOW'), findsOneWidget);
    expect(find.text('31 of 40 online devices have no update waiting (77.5%)'), findsOneWidget);
    expect(find.textContaining('5 installed an update in the last 24 hours'), findsOneWidget);
    expect(find.textContaining('waited 24 hours or more'), findsWidgets);
    expect(find.text('mac-one'), findsNothing);

    await tester.ensureVisible(find.byKey(const Key('system-updates-linux-toggle')));
    await tester.tap(find.byKey(const Key('system-updates-linux-toggle')));
    await tester.pumpAndSettle();
    expect(find.text('mac-one'), findsOneWidget);
  });

  group('the report', () {
    final updates = ReportUpdates(
      mac: systemUpdateStatusFromJson(_json('macOS')),
      linux: systemUpdateStatusFromJson(_json('Linux')),
    );

    ReportSection? section(ReportOptions o, ReportUpdates u) => buildAutonomyReport(autonomyFromJson(<String, dynamic>{}), o, DateTime(2026, 12, 18), updates: u)
        .sections
        .where((s) => s.title == 'Operating system updates, right now')
        .firstOrNull;

    List<String> systems(ReportSection s) => [for (final r in (s.blocks.first as ReportTable).rows) r.first];

    test('starts off, like the other sections that name something', () {
      expect(section(const ReportOptions(), updates), isNull);
    });

    test('has one row for each system that is ticked and read', () {
      expect(systems(section(const ReportOptions(mac: true, linux: true), updates)!), ['macOS', 'Linux']);
      expect(systems(section(const ReportOptions(mac: true), updates)!), ['macOS']);
      expect(systems(section(const ReportOptions(linux: true), updates)!), ['Linux']);
    });

    test('is left out when no system is ticked, or none could be read', () {
      expect(section(const ReportOptions(windows: false, mac: false, linux: false), updates), isNull);
      expect(section(const ReportOptions(windows: true, mac: true, linux: true), const ReportUpdates()), isNull);
    });
  });
}
