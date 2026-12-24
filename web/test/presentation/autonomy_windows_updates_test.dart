import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:kintsugi_web/core/router/app_router.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_windows_updates.dart';

Map<String, dynamic> _json() => {
      'latestReleaseUtc': '2026-12-09T00:00:00Z',
      'daysSinceRelease': 9,
      'onlinePcs': 712,
      'current': 635,
      'updateFailed': 6,
      'updatedLast24Hours': 55,
      'dueSoon': 40,
      'behind': 19,
      'restartPending': 12,
      'oldBuild': 4,
      'cannotTell': 2,
      'offlineBehind': 7,
      'graceDays': 14,
      'devicesTotal': 2,
      'devices': [
        {'hostId': 'h1', 'hostname': 'pc-one', 'online': true, 'state': 'behind', 'reason': 'Windows 26200.8000 is behind 26200.9000', 'daysBehind': 9, 'nextStep': 'Past the grace days. Patch now.'},
        {'hostId': 'h2', 'hostname': 'pc-two', 'online': false, 'state': 'old-build', 'reason': 'Windows 19045.6000 is a build that is no longer serviced', 'nextStep': 'Offline. It cannot update until it connects.'},
      ],
    };

void main() {
  test('the mapper reads every count and the rows, and an absent list is empty', () {
    final status = windowsUpdateStatusFromJson(_json());

    expect(status.onlinePcs, 712);
    expect(status.current, 635);
    expect(status.behind, 19);
    expect(status.offlineBehind, 7);
    expect(status.updateFailed, 6);
    expect(status.updatedLast24Hours, 55);
    expect(status.devices.first.nextStep, 'Past the grace days. Patch now.');
    expect(status.devices.map((d) => d.hostname), ['pc-one', 'pc-two']);
    expect(status.devices.first.daysBehind, 9);
    expect(status.devices.last.daysBehind, isNull);
    expect(windowsUpdateStatusFromJson({}).devices, isEmpty);
  });

  test('the share is one decimal, and an empty fleet is 0%', () {
    expect(windowsUpdatePercent(635, 712), '89.2%');
    expect(windowsUpdatePercent(5, 10), '50%');
    expect(windowsUpdatePercent(0, 0), '0%');
  });

  testWidgets('the card shows the numbers, lists the PCs on demand and opens one', (tester) async {
    final router = GoRouter(routes: [
      GoRoute(
        path: '/',
        builder: (_, _) => Scaffold(body: SingleChildScrollView(child: WindowsUpdatesCard(status: windowsUpdateStatusFromJson(_json())))),
      ),
      GoRoute(path: Routes.hostActivity('h1'), builder: (_, _) => const Text('host page')),
    ]);
    await tester.pumpWidget(MaterialApp.router(theme: AppTheme.light(), routerConfig: router));
    await tester.pumpAndSettle();

    expect(find.text('635'), findsOneWidget);
    expect(find.text('635 of 712 online PCs have the newest update (89.2%)'), findsOneWidget);
    expect(find.textContaining('55 installed an update in the last 24 hours'), findsOneWidget);
    expect(find.text('WHAT NEEDS DOING'), findsOneWidget);
    expect(find.textContaining('Open Failed Updates'), findsOneWidget);
    expect(find.textContaining('Behind and not online'), findsOneWidget);
    expect(find.text('pc-one'), findsNothing);

    await tester.ensureVisible(find.byKey(const Key('windows-updates-toggle')));
    await tester.tap(find.byKey(const Key('windows-updates-toggle')));
    await tester.pumpAndSettle();
    expect(find.text('pc-one'), findsOneWidget);
    expect(find.text('pc-two'), findsOneWidget);

    await tester.ensureVisible(find.text('Open').first);
    await tester.tap(find.text('Open').first);
    await tester.pumpAndSettle();
    expect(find.text('host page'), findsOneWidget);
  });

  testWidgets('with nobody online it says so, never "every online PC has it"', (tester) async {
    final json = {..._json(), 'onlinePcs': 0, 'current': 0, 'updateFailed': 0, 'behind': 0, 'dueSoon': 0, 'restartPending': 0, 'oldBuild': 0, 'cannotTell': 0, 'offlineBehind': 0};
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: Scaffold(body: SingleChildScrollView(child: WindowsUpdatesCard(status: windowsUpdateStatusFromJson(json)))),
    ));

    expect(find.textContaining('No Windows PC is online right now'), findsOneWidget);
    expect(find.text('Every online PC has it.'), findsNothing);
  });
}
