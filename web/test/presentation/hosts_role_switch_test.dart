import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:kintsugi_web/core/widgets/text_bits.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/diagnostics/diagnostics_log.dart';
import 'package:kintsugi_web/core/platform/full_screen.dart';
import 'package:kintsugi_web/core/router/app_router.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/theme/theme_cubit.dart';
import 'package:kintsugi_web/data/models/host_mapper.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/domain/entities/whats_new.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/host_usecases.dart';
import 'package:kintsugi_web/domain/usecases/server_info_usecases.dart';
import 'package:kintsugi_web/domain/usecases/whats_new_usecases.dart';
import 'package:kintsugi_web/presentation/session/session_bloc.dart';
import 'package:shared_preferences/shared_preferences.dart';

import '../support/appearance_fakes.dart';
import 'session_bloc_test.dart' show FakeSessionRepository, blocFor, readySession;

class _FakeServerInfoRepository implements ServerInfoRepository {
  @override
  Future<String> version() => Completer<String>().future;
}

class _Hosts implements HostRepository {
  int reads = 0;

  @override
  Future<List<HostSummary>> list() async {
    reads++;
    return [
      hostFromJson({'id': 'a', 'hostname': 'alpha', 'serialNumber': 'ABC123', 'status': 1, 'department': 'Finance'}),
      hostFromJson({'id': 'b', 'hostname': 'bravo', 'serialNumber': 'XYZ999', 'status': 1}),
      hostFromJson({
        'id': 's',
        'hostname': 'server-one',
        'serialNumber': 'SRV1',
        'status': 1,
        'role': 'Server',
        'operatingSystem': 'Windows Server 2022',
        'operatingSystemUpdateAvailable': true,
        'operatingSystemLatestVersion': '20348.4405',
        'restartRequiredSinceUtc': '2026-12-09T02:00:00Z',
        // IP-1131: three hours before the test runs, so the uptime line has a known answer.
        'lastBootUtc': DateTime.now().toUtc().subtract(const Duration(hours: 3, minutes: 5)).toIso8601String(),
      }),
    ];
  }

  @override
  dynamic noSuchMethod(Invocation invocation) => throw UnimplementedError();
}

class _NothingNew implements WhatsNewRepository {
  @override
  Future<List<WhatsNewUpdate>> updates() async => const [];
}

class _NeverFullScreen implements FullScreenController {
  @override
  bool get isFullScreen => false;

  @override
  Future<bool> enter() async => false;

  @override
  Future<void> exit() async {}

  @override
  Stream<bool> get onChanged => const Stream.empty();
}

/// The Hosts page's "End-user devices | Servers" switch and its `?role=servers` link (IP-1129).
///
/// Pumped through the **real** `createRouter`, because the route is half of it: the switch writes `role` into
/// the address, the route's key leaves `role` out so that does not rebuild the bloc, and the screen follows a
/// changed `role` (Back) on its own. A test that pumped `HostsScreen` alone would pass with all three broken.
void main() {
  late _Hosts hosts;

  setUp(() async {
    SharedPreferences.setMockInitialValues({});
    hosts = _Hosts();
    locator
      ..registerSingleton<SharedPreferences>(await SharedPreferences.getInstance())
      ..registerSingleton<DiagnosticsLog>(DiagnosticsLog())
      ..registerSingleton<FullScreenController>(_NeverFullScreen())
      ..registerSingleton(GetServerVersion(_FakeServerInfoRepository()))
      ..registerSingleton(GetWhatsNew(_NothingNew()))
      ..registerSingleton(GetHosts(hosts))
      ..registerSingleton(RequestHostRemoval(hosts))
      ..registerSingleton(UpdateHostProfiles(hosts));
  });

  tearDown(() => locator.reset());

  Future<GoRouter> pumpApp(WidgetTester tester, String location) async {
    tester.view.physicalSize = const Size(1600, 1000);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    tester.platformDispatcher.defaultRouteNameTestValue = location;
    addTearDown(tester.platformDispatcher.clearDefaultRouteNameTestValue);

    final session = blocFor(FakeSessionRepository(session: readySession()))..add(const SessionRequested());
    final router = createRouter(session);
    addTearDown(router.dispose);
    final preferences = await SharedPreferences.getInstance();

    await tester.pumpWidget(
      MultiBlocProvider(
        providers: [
          BlocProvider.value(value: session),
          BlocProvider(create: (_) => ThemeCubit(preferences)),
          BlocProvider(create: (_) => fakeAppearanceCubit()),
        ],
        child: MaterialApp.router(theme: AppTheme.light(), routerConfig: router),
      ),
    );
    // `pump`, never `pumpAndSettle`: the Hosts screen polls. These clear the session bootstrap, the
    // redirect back from the splash, and the first read of the list.
    await tester.pump();
    await tester.pump();
    await tester.pump();
    return router;
  }

  /// The columns a server has no use for. The Select column's header is a checkbox, keyed `select-all`.
  void expectEndUserColumns(bool shown) {
    final matcher = shown ? findsWidgets : findsNothing;
    expect(find.text('DEPARTMENT'), matcher);
    expect(find.text('LOCATION'), matcher);
    expect(find.byKey(const Key('select-all')), shown ? findsOneWidget : findsNothing);
  }

  testWidgets('/hosts opens on End-user devices, with each side counted on the switch', (tester) async {
    final router = await pumpApp(tester, Routes.hosts);

    expect(router.state.uri.toString(), '/hosts');
    expect(find.byKey(const Key('role-switch')), findsOneWidget);
    expect(find.text('End-user devices (2)'), findsOneWidget);
    expect(find.text('Servers (1)'), findsOneWidget);
    expect(find.text('alpha'), findsOneWidget);
    expect(find.text('bravo'), findsOneWidget);
    expect(find.text('server-one'), findsNothing);
    expectEndUserColumns(true);
    expect(find.text('OS UPDATE'), findsNothing, reason: 'on end-user devices it stays in the details panel');
    expect(find.byKey(const Key('import-open')), findsOneWidget);
    expect(find.text('2 host(s) registered'), findsOneWidget);

    await tester.pumpWidget(const SizedBox());
  });

  testWidgets('/hosts?role=servers opens on Servers, without the columns a server has no use for', (tester) async {
    final router = await pumpApp(tester, Routes.hostsFor(HostRole.server));

    expect(router.state.uri.toString(), '/hosts?role=servers');
    expect(find.text('server-one'), findsOneWidget);
    expect(find.text('alpha'), findsNothing);
    expect(find.text('bravo'), findsNothing);
    expectEndUserColumns(false);
    expect(find.byKey(const Key('import-open')), findsNothing);
    expect(find.text('No department or location'.toUpperCase()), findsNothing);
    expect(find.byKey(const Key('tile-Enrolled in Kintsugi')), findsOneWidget);
    expect(tester.widget<Text>(find.byKey(const Key('tile-Enrolled in Kintsugi'))).data, '1');
    expect(find.text('1 server(s) registered'), findsOneWidget);
    // No grouping by department or location on this side.
    expect(find.byKey(const Key('group-by-department')), findsNothing);
    expect(find.byKey(const Key('group-by-system')), findsOneWidget);

    await tester.pumpWidget(const SizedBox());
  });

  testWidgets('the Servers view shows each server\'s OS update and a restart it is waiting for', (tester) async {
    await pumpApp(tester, Routes.hostsFor(HostRole.server));

    expect(find.text('OS UPDATE · UPTIME'), findsOneWidget);
    final cell = find.byKey(const Key('os-update-s'));
    expect(cell, findsOneWidget);
    expect(find.descendant(of: cell, matching: find.text('UPDATE AVAILABLE')), findsOneWidget);
    expect(find.descendant(of: cell, matching: find.text('20348.4405')), findsOneWidget);
    expect(find.descendant(of: cell, matching: find.text('RESTART NEEDED')), findsOneWidget);

    await tester.pumpWidget(const SizedBox());
  });

  // IP-1131: uptime beneath the OS update, from the boot time the server's agent reports, on Servers only.
  testWidgets('the Servers view shows each server\'s uptime beneath its OS update', (tester) async {
    await pumpApp(tester, Routes.hostsFor(HostRole.server));

    expect(tester.widget<HintText>(find.byKey(const Key('uptime-s'))).text, 'Up 3 hours');

    await tester.pumpWidget(const SizedBox());
    await pumpApp(tester, Routes.hosts);
    expect(find.byKey(const Key('uptime-a')), findsNothing, reason: 'an end-user device shows no uptime column');

    await tester.pumpWidget(const SizedBox());
  });

  // IP-1130: the patch mode, with Last patched beneath it, on Servers only.
  testWidgets('the Servers view shows each server\'s patch mode and when Kintsugi last patched it', (tester) async {
    await pumpApp(tester, Routes.hostsFor(HostRole.server));

    expect(find.text('MODE'), findsOneWidget);
    final cell = find.byKey(const Key('patch-mode-s'));
    expect(find.descendant(of: cell, matching: find.text('Manual')), findsOneWidget);
    expect(find.descendant(of: cell, matching: find.text('Never patched by Kintsugi')), findsOneWidget);

    await tester.pumpWidget(const SizedBox());
    await pumpApp(tester, Routes.hosts);
    expect(find.text('MODE'), findsNothing, reason: 'an end-user device has no patch mode');

    await tester.pumpWidget(const SizedBox());
  });

  testWidgets('a flip from a link keeps its search and filters, in the address and on screen', (tester) async {
    // The asset register's link to a server's serial lands on End-user devices, where it matches nothing.
    final router = await pumpApp(tester, '/hosts?search=SRV1&health=Healthy');
    expect(find.text('server-one'), findsNothing);
    expect(find.text('alpha'), findsNothing);
    final readsBefore = hosts.reads;

    await tester.tap(find.byKey(const Key('role-server')));
    await tester.pump();
    await tester.pump();

    expect(router.state.uri.queryParameters, {'search': 'SRV1', 'health': 'Healthy', 'role': 'servers'});
    expect(hosts.reads, readsBefore, reason: 'the same screen and bloc: only role changed in the address');
    expect(find.text('server-one'), findsOneWidget);
    expect(find.widgetWithText(TextField, 'SRV1'), findsOneWidget);
    expect(find.text('1 of 1 server(s) match the filters'), findsOneWidget, reason: 'the health filter is still applied');

    await tester.tap(find.byKey(const Key('role-endUserDevice')));
    await tester.pump();
    await tester.pump();

    expect(router.state.uri.queryParameters, {'search': 'SRV1', 'health': 'Healthy'});
    expect(hosts.reads, readsBefore);
    expect(find.widgetWithText(TextField, 'SRV1'), findsOneWidget);
    expect(find.text('server-one'), findsNothing);

    await tester.pumpWidget(const SizedBox());
  });

  testWidgets('the switch shows the other side, puts it in the address and keeps the search', (tester) async {
    final router = await pumpApp(tester, Routes.hosts);
    // '1' is in alpha's serial and in the server's, so the search finds one host on each side.
    await tester.enterText(find.byType(TextField).first, '1');
    await tester.pump();
    final readsBefore = hosts.reads;

    await tester.tap(find.byKey(const Key('role-server')));
    await tester.pump();
    await tester.pump();

    expect(router.state.uri.toString(), '/hosts?role=servers');
    expect(hosts.reads, readsBefore, reason: 'the same screen and bloc: the route key leaves role out');
    expect(find.text('server-one'), findsOneWidget);
    expect(find.text('alpha'), findsNothing);
    expect(find.widgetWithText(TextField, '1'), findsOneWidget);
    expectEndUserColumns(false);

    await tester.tap(find.byKey(const Key('role-endUserDevice')));
    await tester.pump();
    await tester.pump();

    expect(router.state.uri.toString(), '/hosts');
    expect(find.text('alpha'), findsOneWidget);
    expect(find.text('server-one'), findsNothing);
    expectEndUserColumns(true);

    await tester.pumpWidget(const SizedBox());
  });

  testWidgets('going back to /hosts from /hosts?role=servers shows End-user devices again', (tester) async {
    final router = await pumpApp(tester, Routes.hostsFor(HostRole.server));
    expect(find.text('server-one'), findsOneWidget);

    // What the browser's Back does: the address changes and nothing presses the switch.
    router.go(Routes.hosts);
    await tester.pump();
    await tester.pump();

    expect(find.text('alpha'), findsOneWidget);
    expect(find.text('server-one'), findsNothing);
    expectEndUserColumns(true);

    await tester.pumpWidget(const SizedBox());
  });
}
