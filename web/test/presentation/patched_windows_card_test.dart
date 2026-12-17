import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/update_history_mapper.dart';
import 'package:kintsugi_web/domain/entities/update_history.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/host_activity_usecases.dart';
import 'package:kintsugi_web/presentation/host_activity/patched_windows_card.dart';

class _Fake implements UpdateHistoryRepository {
  _Fake(this.history);

  final UpdateHistory history;

  @override
  Future<UpdateHistory> get(String hostId) async => history;
}

Map<String, Object?> _entry(String title, String at, {String result = 'Succeeded', String operation = 'Install'}) =>
    {'occurredUtc': at, 'title': title, 'operation': operation, 'result': result};

void main() {
  tearDown(() => locator.reset());

  Future<void> pump(WidgetTester tester, List<Map<String, Object?>> entries, {DateTime? since}) async {
    final history = updateHistoryFromJson(
        {'hostId': 'h', 'hostname': 'PC', 'lastReportedUtc': '2026-12-14T13:00:00+00:00', 'entries': entries});
    locator.registerSingleton(GetUpdateHistory(_Fake(history)));
    await tester.pumpWidget(
      MaterialApp(
        theme: AppTheme.dark(),
        home: Scaffold(
          body: PatchedWindowsCard(hostId: 'h', patchedUtc: DateTime.utc(2026, 12, 14, 12, 11), sinceUtc: since),
        ),
      ),
    );
    await tester.pumpAndSettle();
  }

  testWidgets('lists only the installs that succeeded between the previous line and this one', (tester) async {
    await pump(
      tester,
      [
        _entry('Cumulative Update (KB1)', '2026-12-14T12:05:00+00:00'),
        _entry('Failed one (KB2)', '2026-12-14T12:00:00+00:00', result: 'Failed'),
        _entry('Removed one (KB3)', '2026-12-14T11:50:00+00:00', operation: 'Uninstall'),
        _entry('Too old (KB4)', '2026-12-14T09:00:00+00:00'),
      ],
      since: DateTime.utc(2026, 12, 14, 9, 17),
    );

    expect(find.textContaining('Cumulative Update (KB1)'), findsOneWidget);
    expect(find.textContaining('KB2'), findsNothing);
    expect(find.textContaining('KB3'), findsNothing);
    expect(find.textContaining('KB4'), findsNothing);
  });

  testWidgets('says so when no update names were sent', (tester) async {
    await pump(tester, []);

    expect(find.textContaining('No update names were recorded'), findsOneWidget);
  });
}
