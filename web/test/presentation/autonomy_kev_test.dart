import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/domain/entities/autonomy.dart';
import 'package:kintsugi_web/domain/entities/kev_coverage.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_kev.dart';

import '../support/kev_coverage.dart';

KevBacklogPoint _day(DateTime d, {int open = 40, int within = 25, int overdue = 15, int due = 6, int notSeen = 9, String? cve = 'CVE-2026-0001', int devices = 31, KevCoverage? coverage}) =>
    KevBacklogPoint(
      dateUtc: d,
      coverage: coverage,
      devicesOpen: open,
      withinTarget: within,
      overdue: overdue,
      dueWithin24Hours: due,
      overdueNotSeen7Days: notSeen,
      topCveId: cve,
      topCveDevices: devices,
    );

final _today = DateTime.utc(2026, 11, 27);

KevBacklog _backlog({int recorded = 0, KevBacklogPoint? today, KevCoverage? coverage}) => KevBacklog(
      series: [for (var i = recorded; i > 0; i--) _day(_today.subtract(Duration(days: i)), open: 30 + i, within: 20, overdue: 10 + i, coverage: coverage)],
      today: today ?? _day(_today, coverage: coverage),
      coverage: coverage,
      target: 'x',
    );

void main() {
  test('the mapper reads the server\'s answer, and is happy with a day nobody recorded yet', () {
    final kev = kevBacklogFromJson({
      'basis': 'kintsugi-detection-48h-v1',
      'syncedAtUtc': '2026-11-27T00:00:00Z',
      'series': [
        {'dateUtc': '2026-11-26T00:00:00+00:00', 'devicesOpen': 5, 'withinTarget': 3, 'overdue': 2, 'dueWithin24Hours': 1, 'overdueNotSeen7Days': 1, 'topCveId': 'CVE-2026-0001', 'topCveDevices': 4},
      ],
      'today': {'dateUtc': '2026-11-27T00:00:00+00:00', 'devicesOpen': 6, 'withinTarget': 3, 'overdue': 3, 'dueWithin24Hours': 0, 'overdueNotSeen7Days': 0, 'topCveId': null, 'topCveDevices': 0},
      'validUntilUtc': '2026-11-27T00:15:00Z',
      'target': 'A device is overdue when…',
    });

    expect(kev.points.length, 2);
    expect(kev.validUntilUtc, DateTime.utc(2026, 11, 27, 0, 15));
    expect(kev.series.single.dateUtc, DateTime.utc(2026, 11, 26));
    expect(kev.today!.overdue, 3);
    expect(kev.today!.topCveId, isNull);
    expect(kevBacklogFromJson({'today': <String, dynamic>{}}).series, isEmpty);
  });

  test('a missing or different policy discards the whole series, including a plausible current point', () {
    for (final basis in [null, 'catalogue-14-days']) {
      final point = {'dateUtc': '2026-11-27T00:00:00Z', 'devicesOpen': 3, 'overdue': 1, 'withinTarget': 2, 'dueWithin24Hours': 0};
      final reading = kevBacklogFromJson({
        'basis': ?basis,
        'syncedAtUtc': '2026-11-27T00:00:00Z',
        'validUntilUtc': '2026-11-27T00:15:00Z',
        'today': point,
        'series': [point],
      });
      expect(reading.today, isNull);
      expect(reading.series, isEmpty);
    }
  });

  group('Patch Tuesday', () {
    test('is the second Tuesday of each month in the range', () {
      expect(patchTuesdays(DateTime.utc(2026, 10, 3), DateTime.utc(2026, 11, 27)), [DateTime.utc(2026, 10, 13), DateTime.utc(2026, 11, 10)]);
    });

    test('leaves out a month whose Patch Tuesday falls outside the range, and includes both ends', () {
      expect(patchTuesdays(DateTime.utc(2026, 11, 11), DateTime.utc(2026, 12, 7)), isEmpty);
      expect(patchTuesdays(DateTime.utc(2026, 11, 10), DateTime.utc(2026, 11, 10)), [DateTime.utc(2026, 11, 10)]);
    });
  });

  group('the axis', () {
    test('is three round steps above the highest value', () {
      expect(kevAxis(152), (max: 300.0, step: 100.0));
      expect(kevAxis(7), (max: 15.0, step: 5.0));
      expect(kevAxis(433).max, greaterThanOrEqualTo(433));
    });

    test('still has a scale with nothing to show', () {
      expect(kevAxis(0), (max: 3.0, step: 1.0));
    });
  });

  group('hovering', () {
    test('finds the nearest day, and stays inside the days drawn', () {
      final days = [for (var d = 0; d < 4; d++) DateTime.utc(2026, 11, 20 + d)];
      expect(kevIndexAt(0, 300, days), 0);
      expect(kevIndexAt(300, 300, days), 3);
      expect(kevIndexAt(160, 300, days), 2);
      expect(kevIndexAt(-20, 300, days), 0);
      expect(kevIndexAt(999, 300, days), 3);
      expect(kevIndexAt(50, 300, [days.first]), 0);
    });

    test('goes by date, so a missed day does not move the hover line off the cursor', () {
      // 20 Nov, 21 Nov, then nothing until 24 Nov: the third point sits at the right edge, not a third of the way.
      final days = [DateTime.utc(2026, 11, 20), DateTime.utc(2026, 11, 21), DateTime.utc(2026, 11, 24)];
      expect(kevIndexAt(150, 300, days), 1); // 2 days of 4: the 21st is nearer (1 day) than the 24th (2 days)
      expect(kevIndexAt(250, 300, days), 2);
    });
  });

  test('coverage is low when fewer than half the subjects are assessed', () {
    expect(kevCoverageLow(3, 1203), isTrue);
    expect(kevCoverageLow(900, 100), isFalse);
    expect(kevCoverageLow(5, 5), isFalse);
  });

  test('the chart keeps gaps for partial, unknown and differently assessed days', () {
    KevBacklogPoint before(int days, KevCoverage? coverage) =>
        _day(_today.subtract(Duration(days: days)), coverage: coverage);
    final first = before(4, completeCoverage);
    final today = _day(_today, coverage: completeCoverage);
    final reading = KevBacklog(
      series: [first, before(3, null), before(2, previousCoverage), before(1, partialCoverage)],
      today: today,
      target: '',
    );
    expect(reading.trendPoints, [first, today]);
    expect(_backlog(coverage: completeCoverage, today: _day(_today, coverage: partialCoverage)).trendPoints, isEmpty);
    expect(_backlog(coverage: partialCoverage, today: today).trendPoints, isEmpty);
    expect(_backlog(coverage: previousCoverage, today: today).trendPoints, isEmpty);
  });

  group('the card', () {
    Future<void> pump(WidgetTester tester, KevBacklog backlog, {int? assessed, int? notAssessed, GoRouter? router, double width = 900}) async {
      tester.view.physicalSize = Size(width, 900);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.reset);
      final home = Scaffold(
        body: SingleChildScrollView(child: KevBacklogChart(backlog: backlog, assessed: assessed, notAssessed: notAssessed)),
      );
      await tester.pumpWidget(
        router == null
            ? MaterialApp(theme: AppTheme.light(), home: home)
            : MaterialApp.router(theme: AppTheme.light(), routerConfig: router),
      );
      await tester.pump();
    }

    testWidgets('a stale or legacy reading is unavailable and never zero', (tester) async {
      for (final raw in [null, {'devicesOpen': 41, 'dueWithin7Days': 3}, {'devicesOpen': 0, 'dueWithin24Hours': 0}]) {
        await pump(tester, kevBacklogFromJson({'basis': 'kintsugi-detection-48h-v1', 'today': raw}));
        expect(find.byKey(const Key('kev-unavailable')), findsOneWidget);
        expect(find.byKey(const Key('kev-overdue')), findsNothing);
      }
    });

    testWidgets('says it started today when there is only one day, and draws no history', (tester) async {
      await pump(tester, _backlog(coverage: completeCoverage));

      expect(tester.takeException(), isNull);
      expect(find.byKey(const Key('kev-first-day')), findsOneWidget);
      expect(find.text('Recording started today. The chart fills in one day at a time.'), findsOneWidget);
    });

    testWidgets('has no first-day note once there is a history', (tester) async {
      await pump(tester, _backlog(recorded: 5, coverage: completeCoverage));

      expect(tester.takeException(), isNull);
      expect(find.byKey(const Key('kev-first-day')), findsNothing);
      expect(find.byKey(const Key('kev-trend')), findsOneWidget);
      expect(find.textContaining('Complete KEV coverage'), findsOneWidget);
    });

    testWidgets('shows today\'s figures beside the chart', (tester) async {
      await pump(tester, _backlog());

      expect(find.descendant(of: find.byKey(const Key('kev-within')), matching: find.text('25')), findsOneWidget);
      expect(find.descendant(of: find.byKey(const Key('kev-overdue')), matching: find.text('15')), findsOneWidget);
      expect(find.text('6 due soon'), findsOneWidget);
      expect(find.text('9 not seen in 7+ days'), findsOneWidget);
    });

    testWidgets('leaves out the due and not-seen lines when there are none', (tester) async {
      await pump(tester, _backlog(today: _day(_today, due: 0, notSeen: 0)));

      expect(find.byKey(const Key('kev-due')), findsNothing);
      expect(find.byKey(const Key('kev-not-seen')), findsNothing);
    });

    testWidgets('warns when most of the fleet is unassessed, and only then', (tester) async {
      await pump(tester, _backlog(), assessed: 3, notAssessed: 1203);
      expect(find.byKey(const Key('kev-coverage-titles')), findsOneWidget);
      expect(find.textContaining('Only 3 of 1206 applications and operating systems have been assessed'), findsOneWidget);
    });

    testWidgets('legacy subject totals cannot certify a complete trend', (tester) async {
      await pump(tester, _backlog(), assessed: 900, notAssessed: 100);
      expect(find.byKey(const Key('kev-coverage-titles')), findsNothing);
      expect(find.text('KEV coverage unknown'), findsOneWidget);
      expect(find.byKey(const Key('kev-trend')), findsNothing);
    });

    testWidgets('partial zero separates held detections and overlapping gaps on a narrow card', (tester) async {
      final zero = _day(_today, open: 0, within: 0, overdue: 0, due: 0, notSeen: 0, cve: null, devices: 0);
      await pump(tester, _backlog(recorded: 2, coverage: partialCoverage, today: zero), width: 300,
          assessed: 1, notAssessed: 100);
      expect(tester.takeException(), isNull);
      expect(find.textContaining('Open KEVs detected on 0 devices.'), findsOneWidget);
      expect(find.textContaining('Partial KEV coverage · 44 of 48 managed devices had at least one check'), findsOneWidget);
      expect(find.textContaining('7 previous detections held for verification, excluded from current counts'), findsOneWidget);
      expect(find.textContaining('Apps 180/250 · Operating systems 9/11 · Packages 2650/3000'), findsOneWidget);
      expect(find.textContaining('Device gaps (may overlap) · 1 missing inventory · 2 stale · 3 pending · 4 failed · 1 unsupported'), findsOneWidget);
      expect(find.textContaining('5 unmapped titles · 6 titles with suggested mappings'), findsOneWidget);
      expect(find.textContaining('8 uncertain findings · 9 unresolved advisories'), findsOneWidget);
      expect(find.byKey(const Key('kev-coverage-titles')), findsNothing);
      expect(find.byKey(const Key('kev-trend')), findsNothing);
      expect(find.byKey(const Key('kev-top-cve')), findsNothing);
      expect(find.textContaining('7 devices'), findsNothing);
      final installations = tester.widget<Text>(find.textContaining('Installations assessed'));
      expect(installations.semanticsLabel, contains('180 of 250 applications'));
    });

    testWidgets('an unavailable backlog can explain holds without quoting a device count', (tester) async {
      await pump(tester, KevBacklog(series: const [], today: null, target: '', coverage: partialCoverage));
      expect(find.byKey(const Key('kev-unavailable')), findsOneWidget);
      expect(find.textContaining('KEV results unavailable'), findsOneWidget);
      expect(find.textContaining('7 previous detections held'), findsOneWidget);
      expect(find.textContaining('Open KEVs detected on'), findsNothing);
      expect(find.byKey(const Key('kev-trend')), findsNothing);
    });

    testWidgets('has no CVE line when no exploited CVE is open', (tester) async {
      await pump(tester, _backlog(today: _day(_today, open: 0, within: 0, overdue: 0, due: 0, notSeen: 0, cve: null, devices: 0)));

      expect(tester.takeException(), isNull);
      expect(find.byKey(const Key('kev-top-cve')), findsNothing);
    });

    testWidgets('the CVE on the most devices opens that CVE on CVE Reporting', (tester) async {
      final router = GoRouter(routes: [
        GoRoute(
          path: '/',
          builder: (_, _) => Scaffold(body: SingleChildScrollView(child: KevBacklogChart(backlog: _backlog()))),
        ),
        GoRoute(path: '/vulnerabilities', builder: (_, state) => Scaffold(body: Text('vulns ${state.uri.query}'))),
      ]);
      await pump(tester, _backlog(), router: router);

      expect(find.textContaining('CVE-2026-0001 · 31 devices'), findsOneWidget);
      await tester.tap(find.byKey(const Key('kev-top-cve')));
      await tester.pumpAndSettle();

      expect(find.text('vulns exploited=0&cve=CVE-2026-0001'), findsOneWidget);
    });

    testWidgets('a complete trend stacks on a narrow card and remains hoverable', (tester) async {
      await pump(tester, _backlog(recorded: 5, coverage: completeCoverage), width: 300);
      final chart = find.byKey(const Key('kev-trend'));
      expect(tester.getBottomLeft(chart).dy, lessThan(tester.getTopLeft(find.byKey(const Key('kev-within'))).dy));
      final mouse = await tester.createGesture(kind: PointerDeviceKind.mouse);
      addTearDown(mouse.removePointer);

      await mouse.moveTo(tester.getCenter(chart));
      await tester.pump();
      await mouse.moveTo(const Offset(2000, 2000));
      await tester.pump();

      expect(tester.takeException(), isNull);
    });
  });
}
