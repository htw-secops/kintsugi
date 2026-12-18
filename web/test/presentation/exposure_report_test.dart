import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/domain/entities/autonomy.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/autonomy_usecases.dart';
import 'package:kintsugi_web/presentation/autonomy/exposure_report_dialog.dart';

import '../support/kev_coverage.dart';

class _UnavailableReport extends Fake implements AutonomyRepository {
  @override
  Future<ExposureReport> exposureReport() async => throw const ApiException('Waiting for a current assessment.');
}

Map<String, dynamic> _json({String? zeroBy}) => {
  'basis': 'kintsugi-detection-48h-v1',
  'asOfUtc': '2026-12-17T12:00:00Z',
  'devicesOpen': 4,
  'devicesPastTarget': 3,
  'cvesOpen': 2,
  'deviceCvePairs': 5,
  'oldestListedUtc': '2026-09-01T00:00:00Z',
  'newestListedUtc': '2026-12-10T00:00:00Z',
  'oldestFirstSeenUtc': null,
  'newestFirstSeenUtc': null,
  'ageBands': [
    {'label': 'Under 24 hours', 'count': 1},
    {'label': 'Over 48 hours', 'count': 4},
  ],
  'severityBands': [
    {'label': 'Critical', 'count': 1},
  ],
  'zeroByUtc': zeroBy,
  'zeroByNote': zeroBy == null ? 'Not enough history to estimate.' : 'Estimate only.',
  'rows': [
    {
      'cveId': 'CVE-2026-1',
      'cvssScore': 9.8,
      'severity': 'Critical',
      'listedUtc': '2026-09-01T00:00:00Z',
      'dueUtc': null,
      'devices': 3,
      'firstSeenUtc': null,
    },
  ],
};

void main() {
  test('a previous policy or a missing count cannot be labelled as a current 48-hour report', () {
    for (final data in [
      _json()..remove('basis'),
      _json()..['basis'] = 'catalogue-14-days',
      _json()..remove('devicesPastTarget'),
    ]) {
      expect(() => exposureReportFromJson(data), throwsA(isA<ApiException>()));
    }
    expect(exposureReportCsvUrl, '/api/admin/autonomy/v2/exposure-report.csv');
  });

  test('the mapper reads dates, bands and rows, and keeps nulls as null', () {
    final r = exposureReportFromJson(_json());
    expect(r.devicesOpen, 4);
    expect(r.oldestListedUtc, DateTime.utc(2026, 9, 1));
    expect(r.oldestFirstSeenUtc, isNull);
    expect(r.zeroByUtc, isNull);
    expect(r.ageBands.last.count, 4);
    expect(r.rows.single.cvssScore, 9.8);
    expect(r.rows.single.dueUtc, isNull);
  });

  testWidgets('an unavailable report gives a reason without showing any counts or forecast', (tester) async {
    locator.registerSingleton(GetExposureReport(_UnavailableReport()));
    addTearDown(() => locator.reset());
    tester.view.physicalSize = const Size(320, 540);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(const MaterialApp(home: Scaffold(body: ExposureReportDialog())));
    await tester.pumpAndSettle();
    expect(tester.takeException(), isNull);
    expect(find.text('KEV report unavailable. Waiting for a current assessment.'), findsOneWidget);
    expect(find.byKey(const Key('exposure-summary')), findsNothing);
    expect(find.byKey(const Key('exposure-zero')), findsNothing);
  });

  testWidgets('a legacy report retains verified counts but cannot claim a forecast', (tester) async {
    final data = _json(zeroBy: '2026-12-31T00:00:00Z');
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(body: ExposureReportBody(report: exposureReportFromJson(data))),
      ),
    );

    expect(find.byKey(const Key('exposure-summary')), findsOneWidget);
    expect(find.textContaining('Open KEVs detected on 4 devices. 3 past the 48-hour target.'), findsOneWidget);
    expect(find.byKey(const Key('exposure-seen')), findsOneWidget);
    expect(find.textContaining('none recorded'), findsOneWidget);
    expect(find.text('KEV coverage unknown'), findsOneWidget);
    expect(find.textContaining('Estimate only.'), findsNothing);
    expect(find.byKey(const Key('exposure-zero')), findsNothing);
    expect(find.byKey(const Key('exposure-floor')), findsOneWidget);
  });

  testWidgets('partial zero never repeats an all-clear note or forecast, even on a narrow screen', (tester) async {
    final data = {
      ..._json(zeroBy: '2026-12-31T00:00:00Z'),
      'zeroByNote': 'Already at zero.',
      'coverage': kevCoverageJson(),
      'devicesOpen': 0,
      'devicesPastTarget': 0,
      'deviceCvePairs': 0,
      'cvesOpen': 0,
      'rows': [],
      'ageBands': [],
      'severityBands': [],
    };
    tester.view.physicalSize = const Size(320, 480);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(body: ExposureReportBody(report: exposureReportFromJson(data))),
      ),
    );
    expect(tester.takeException(), isNull);
    expect(find.textContaining('Open KEVs detected on 0 devices.'), findsOneWidget);
    expect(find.textContaining('Partial KEV coverage'), findsOneWidget);
    expect(find.textContaining('7 previous detections held'), findsOneWidget);
    expect(find.byKey(const Key('exposure-listed')), findsNothing);
    expect(find.text('By severity (CVEs)'), findsNothing);
    expect(find.textContaining('Already at zero.'), findsNothing);
    expect(find.byKey(const Key('exposure-zero')), findsNothing);
    expect(find.text('A forecast needs complete KEV coverage.'), findsOneWidget);
  });

  testWidgets('complete coverage preserves the reason an estimate is missing', (tester) async {
    final data = _json()..['coverage'] = kevCoverageJson(partial: false);
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(body: ExposureReportBody(report: exposureReportFromJson(data))),
      ),
    );
    expect(find.textContaining('No date. Not enough history'), findsOneWidget);
    expect(find.byKey(const Key('exposure-floor')), findsNothing);
  });

  testWidgets('a complete report shows the estimate with its own note', (tester) async {
    final data = _json(zeroBy: '2026-12-31T00:00:00Z')..['coverage'] = kevCoverageJson(partial: false);
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(body: ExposureReportBody(report: exposureReportFromJson(data))),
      ),
    );

    expect(find.textContaining('Complete KEV coverage'), findsOneWidget);
    expect(find.textContaining('Estimate only.'), findsOneWidget);
    expect(find.textContaining('No date.'), findsNothing);
  });
}
