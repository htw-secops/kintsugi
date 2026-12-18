import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/presentation/autonomy/exposure_report_dialog.dart';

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
        {'cveId': 'CVE-2026-1', 'cvssScore': 9.8, 'severity': 'Critical', 'listedUtc': '2026-09-01T00:00:00Z', 'dueUtc': null, 'devices': 3, 'firstSeenUtc': null},
      ],
    };

void main() {
  test('a previous policy or a missing count cannot be labelled as a current 48-hour report', () {
    for (final data in [_json()..remove('basis'), _json()..['basis'] = 'catalogue-14-days', _json()..remove('devicesPastTarget')]) {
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

  testWidgets('the report says the figures are a floor, and gives no date when there is none', (tester) async {
    await tester.pumpWidget(MaterialApp(home: Scaffold(body: ExposureReportBody(report: exposureReportFromJson(_json())))));

    expect(find.byKey(const Key('exposure-summary')), findsOneWidget);
    expect(find.textContaining('Devices with an exploited CVE open: 4 (3 past the 48-hour target)'), findsOneWidget);
    expect(find.byKey(const Key('exposure-seen')), findsOneWidget);
    expect(find.textContaining('none recorded'), findsOneWidget);
    expect(find.textContaining('No date. Not enough history'), findsOneWidget);
    expect(find.byKey(const Key('exposure-floor')), findsOneWidget);
  });

  testWidgets('an estimate is shown with its own note', (tester) async {
    await tester.pumpWidget(MaterialApp(home: Scaffold(body: ExposureReportBody(report: exposureReportFromJson(_json(zeroBy: '2026-12-31T00:00:00Z'))))));

    expect(find.textContaining('Estimate only.'), findsOneWidget);
    expect(find.textContaining('No date.'), findsNothing);
  });
}
