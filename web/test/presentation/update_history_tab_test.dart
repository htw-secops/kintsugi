import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/update_history_mapper.dart';
import 'package:kintsugi_web/domain/entities/update_history.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/host_activity_usecases.dart';
import 'package:kintsugi_web/presentation/host_activity/update_history_tab.dart';

class _Fake implements UpdateHistoryRepository {
  _Fake(this.history);

  final UpdateHistory history;

  @override
  Future<UpdateHistory> get(String hostId) async => history;
}

UpdateHistory _history(List<Map<String, Object?>> entries, {String? last = '2026-12-14T06:10:00+00:00', bool retrying = false, Map<String, Object?> retry = const {}}) =>
    updateHistoryFromJson(
        {'hostId': 'h', 'hostname': 'LAPTOP-0042', 'lastReportedUtc': last, 'retrying': retrying, ...retry, 'entries': entries});

Map<String, Object?> _entry(String title, String result,
        {String operation = 'Install', String? code, String? cause, String? explanation, String? fix}) =>
    {
      'occurredUtc': '2026-12-13T03:12:00+00:00',
      'title': title,
      'operation': operation,
      'result': result,
      'errorCode': code,
      'causeTitle': cause,
      'explanation': explanation,
      'suggestedFix': fix,
    };

void main() {
  tearDown(() => locator.reset());

  Future<void> pump(WidgetTester tester, UpdateHistory history) async {
    locator.registerSingleton(GetUpdateHistory(_Fake(history)));
    tester.view.physicalSize = const Size(1400, 1000);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(
      MaterialApp(
        theme: AppTheme.dark(),
        home: const Scaffold(body: SingleChildScrollView(child: UpdateHistoryTab(hostId: 'h'))),
      ),
    );
    await tester.pumpAndSettle();
  }

  testWidgets('a PC that has not sent its history says so', (tester) async {
    await pump(tester, _history([], last: null));

    expect(find.textContaining('has not sent its update history yet'), findsOneWidget);
  });

  testWidgets('rows show the title, the action and a failure with its code', (tester) async {
    await pump(tester, _history([
      _entry('2026-12 Cumulative Update (KB5132061)', 'Failed', code: '0x80070070'),
      _entry('Defender update (KB2267602)', 'Succeeded', operation: 'Uninstall'),
    ]));

    expect(find.text('2026-12 Cumulative Update (KB5132061)'), findsOneWidget);
    expect(find.text('0x80070070'), findsOneWidget);
    expect(find.text('Uninstall'), findsOneWidget);
    expect(find.textContaining('LAPTOP-0042'), findsOneWidget);
  });

  testWidgets('finished with errors reads as Failed, never as a half success, and a cause and the retry are shown', (tester) async {
    await pump(
      tester,
      _history([
        _entry('KB1', 'SucceededWithErrors',
            code: '0x80070070', cause: 'Not enough disk space', explanation: 'The drive is full.', fix: 'Free some space.'),
      ], retrying: true, retry: {'retriesUsed': 1, 'maxRetries': 3}),
    );

    expect(find.text('FAILED'), findsOneWidget);
    expect(find.textContaining('SUCCEEDED WITH ERRORS'), findsNothing);
    expect(find.textContaining('treats it as failed and retries it'), findsOneWidget);
    expect(find.text('Not enough disk space'), findsOneWidget);
    expect(find.text('What to do: Free some space.'), findsOneWidget);
    expect(find.textContaining('tried 1 of 3 times'), findsOneWidget);
  });

  testWidgets('the banner says when the tries are used up and when a retry cannot help', (tester) async {
    await pump(tester, _history([_entry('KB1', 'Failed')], retrying: true, retry: {'retriesUsed': 3, 'maxRetries': 3, 'retryStopped': true}));
    expect(find.textContaining('tried 3 times and has stopped'), findsOneWidget);
  });

  testWidgets('a cause a retry cannot fix says Kintsugi does not retry it', (tester) async {
    await pump(tester, _history([_entry('KB1', 'Failed')], retrying: true, retry: {'autoRetry': false}));
    expect(find.textContaining('does not retry this one'), findsOneWidget);
  });

  testWidgets('Failed only hides the rest', (tester) async {
    await pump(tester, _history([_entry('KB1', 'Succeeded'), _entry('KB2', 'Failed', code: '0x80070070'), _entry('KB3', 'SucceededWithErrors')]));

    await tester.tap(find.byKey(const Key('update-history-filter')));
    await tester.pump();
    expect(find.text('KB1'), findsNothing);
    expect(find.text('KB2'), findsOneWidget);
    expect(find.text('KB3'), findsOneWidget);
  });

  test('a result the app does not know reads as failed, and the mapper keeps the order the server sent', () {
    final history = _history([_entry('KB1', 'Brand new'), _entry('KB2', 'SucceededWithErrors')]);

    expect(history.entries.map((e) => e.title), ['KB1', 'KB2']);
    expect(history.entries.first.result, UpdateHistoryResult.failed);
    expect(history.entries.last.result, UpdateHistoryResult.succeededWithErrors);
  });
}
