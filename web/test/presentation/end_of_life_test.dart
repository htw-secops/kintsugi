import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/presentation/autonomy/end_of_life_dialog.dart';

Map<String, dynamic> _json() => {
      'asOfUtc': '2026-12-17T09:00:00Z',
      'sourceFetchedUtc': '2026-12-17T06:00:00Z',
      'devicesChecked': 6,
      'devicesEndOfLife': 3,
      'devicesEndingSoon': 1,
      'devicesUnknown': 1,
      'sourceNote': 'End dates come from endoflife.date.',
      'rows': [
        {'operatingSystem': 'Apple macOS: macOS 14 (Sonoma)', 'devices': 3, 'status': 'EndOfLife', 'endOfLife': '2026-09-14', 'note': null},
        {'operatingSystem': 'Ubuntu: 24.04', 'devices': 1, 'status': 'EndsSoon', 'endOfLife': '2027-02-01', 'note': null},
        {'operatingSystem': 'Arch Linux', 'devices': 1, 'status': 'Unknown', 'endOfLife': null, 'note': 'No end-of-life data is held.'},
        {'operatingSystem': 'Windows: 11', 'devices': 1, 'status': 'NewWord', 'endOfLife': null, 'note': null},
      ],
    };

void main() {
  test('the mapper reads counts, dates and notes, and an unknown status word reads as Unknown', () {
    final r = endOfLifeReportFromJson(_json());

    expect(r.devicesEndOfLife, 3);
    expect(r.sourceFetchedUtc, DateTime.utc(2026, 12, 17, 6));
    expect(r.rows.first.endOfLife, DateTime(2026, 9, 14));
    expect(r.rows[2].note, 'No end-of-life data is held.');
    expect(r.rows.last.status, 'Unknown');
  });

  test('a report with no rows or dates still maps', () {
    final r = endOfLifeReportFromJson({});

    expect(r.rows, isEmpty);
    expect(r.sourceFetchedUtc, isNull);
  });

  testWidgets('the body gives the counts, each row with its end date, and says what unknown means', (tester) async {
    await tester.pumpWidget(MaterialApp(home: Scaffold(body: EndOfLifeBody(report: endOfLifeReportFromJson(_json())))));

    expect(find.text('Devices checked: 6. Support ended: 3. Ends within 90 days: 1. Unknown: 1.'), findsOneWidget);
    expect(find.text('Apple macOS: macOS 14 (Sonoma) · 3 devices'), findsOneWidget);
    expect(find.text('Support ended · ends 14 Sep 2026'), findsOneWidget);
    expect(find.text('Ends soon · ends 1 Feb 2027'), findsOneWidget);
    expect(find.text('No end-of-life data is held.'), findsOneWidget);
    expect(find.textContaining('Supported'), findsNothing);
  });
}
