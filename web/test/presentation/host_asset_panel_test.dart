import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/platform/page_navigator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/widgets/status_chip.dart';
import 'package:kintsugi_web/data/models/host_mapper.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/presentation/hosts/host_details_panel.dart';

class _Navigator implements PageNavigator {
  final opened = <String>[];

  @override
  void openInNewTab(String url) => opened.add(url);

  @override
  dynamic noSuchMethod(Invocation invocation) => throw UnimplementedError();
}

HostSummary _host({String? encryption, Map<String, dynamic>? asset, String? windowsUpgrade}) => hostFromJson({
      'id': 'a',
      'hostname': 'alpha',
      'serialNumber': 'ABC123',
      'status': 1,
      'assignedShortName': 'Alex M.',
      'hasAssignedPerson': true,
      'lastLoggedInUser': 'someone.else',
      'diskEncryption': encryption,
      'asset': asset,
      'windowsUpgrade': windowsUpgrade,
    });

/// The host panel's disk encryption fact and its Asset section. The checks are the register's, drawn as
/// sent: this file pins that a check appears exactly when the server listed it, never because of
/// anything the client could compare (the host here has a holder and a different last user, and no
/// check unless one is sent).
void main() {
  late _Navigator navigator;

  setUp(() => locator.registerSingleton<PageNavigator>(navigator = _Navigator()));
  tearDown(() => locator.reset());

  Future<void> pump(WidgetTester tester, HostSummary host) async {
    tester.view.physicalSize = const Size(600, 2400);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: Scaffold(body: HostDetailsPanel(host: host))));
  }

  StatusChip chip(WidgetTester tester, String label) =>
      tester.widget<StatusChip>(find.byWidgetPredicate((w) => w is StatusChip && w.label == label));

  testWidgets('disk encryption: Off is red, Suspended amber, On green, and absent hides the fact', (tester) async {
    for (final (state, label, key) in [
      ('off', 'Off', 'patch-failed'),
      ('suspended', 'Suspended', 'update-available'),
      ('on', 'On', 'up-to-date'),
      ('unknown', 'Unknown', 'unknown'),
    ]) {
      await pump(tester, _host(encryption: state));
      expect(find.text('Disk encryption'), findsOneWidget, reason: state);
      expect(chip(tester, label).statusKey, key, reason: state);
    }

    await pump(tester, _host());
    expect(find.text('Disk encryption'), findsNothing);
  });

  testWidgets('why Windows is not being upgraded shows only when the server says so', (tester) async {
    await pump(tester, _host(windowsUpgrade: "Kintsugi is repairing Windows' upgrade check"));
    expect(find.text('Windows upgrade'), findsOneWidget);
    expect(find.text("Kintsugi is repairing Windows' upgrade check"), findsOneWidget);

    await pump(tester, _host(windowsUpgrade: '  '));
    expect(find.text('Windows upgrade'), findsNothing);
    await pump(tester, _host());
    expect(find.text('Windows upgrade'), findsNothing);
  });

  testWidgets('no asset, no Asset section', (tester) async {
    await pump(tester, _host());
    expect(find.text('ASSET'), findsNothing);
    expect(find.text('Asset tag'), findsNothing);
  });

  testWidgets('the Asset section shows what the register sent, and its links open in a new tab', (tester) async {
    await pump(
      tester,
      _host(asset: {
        'assetTag': 'A-01234',
        'status': 'In Use',
        'statusSince': '2026-10-14',
        'site': 'North',
        'office': 'North Central',
        'officeLeaderShortName': 'Sam E.',
        'deviceType': 'Admin Laptop',
        'refreshDue': '2030-10-14',
        'warrantyEnd': '2029-10-14',
        'checks': [
          {'key': 'wrong_holder', 'label': 'In use, but signed in by someone else', 'tag': 'Wrong holder'},
        ],
        'workflows': [
          {'kind': 'claim', 'state': 'Waiting for approval', 'since': '2026-11-28', 'url': 'https://register.example.com/w/1'},
        ],
        'assetUrl': 'https://assets.example.com/hardware/7',
        'registerUrl': 'https://register.example.com/d/A-01234',
        'receivedAtUtc': '2026-12-01T00:40:00+00:00',
      }),
    );

    expect(find.text('ASSET'), findsOneWidget);
    expect(chip(tester, 'Wrong holder').statusKey, 'update-available');
    expect(find.text('In use, but signed in by someone else'), findsOneWidget);
    expect(find.text('A-01234'), findsOneWidget);
    expect(find.text('In Use · since 14 Oct 2026'), findsOneWidget);
    // The holder is the assigned person's short name, the same one the Assigned person section shows.
    expect(find.text('Alex M.'), findsNWidgets(2));
    expect(find.text('North'), findsOneWidget);
    expect(find.text('North Central'), findsOneWidget);
    expect(find.text('Sam E.'), findsOneWidget);
    expect(find.text('Admin Laptop'), findsOneWidget);
    expect(find.text('14 Oct 2030'), findsOneWidget);
    expect(find.text('14 Oct 2029'), findsOneWidget);
    expect(find.textContaining('Kintsugi last received this from the asset register'), findsOneWidget);

    await tester.tap(find.text('Claim · Waiting for approval · since 28 Nov 2026'));
    await tester.tap(find.byKey(const Key('asset-record-link')));
    await tester.tap(find.byKey(const Key('asset-register-link')));
    expect(navigator.opened, [
      'https://register.example.com/w/1',
      'https://assets.example.com/hardware/7',
      'https://register.example.com/d/A-01234',
    ]);
  });

  testWidgets('a register that sent no checks gets no badge, whatever the client could compare', (tester) async {
    await pump(tester, _host(asset: {'assetTag': 'A-01234', 'status': 'In Use', 'checks': []}));

    expect(find.text('ASSET'), findsOneWidget);
    expect(
      find.byWidgetPredicate((w) => switch (w.key) {
            ValueKey<String>(:final value) => value.startsWith('asset-check-'),
            _ => false,
          }),
      findsNothing,
    );
    expect(find.byKey(const Key('asset-record-link')), findsNothing);
  });
}
