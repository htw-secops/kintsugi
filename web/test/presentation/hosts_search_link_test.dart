import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/diagnostics/diagnostics_log.dart';
import 'package:kintsugi_web/core/platform/full_screen.dart';
import 'package:kintsugi_web/core/router/app_router.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/theme/theme_cubit.dart';
import 'package:kintsugi_web/data/models/host_mapper.dart';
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
      hostFromJson({'id': 'a', 'hostname': 'alpha', 'serialNumber': 'ABC123', 'status': 1}),
      hostFromJson({'id': 'b', 'hostname': 'bravo', 'serialNumber': 'XYZ999', 'status': 1}),
    ];
  }

  @override
  dynamic noSuchMethod(Invocation invocation) => throw UnimplementedError();
}

// The shell route builds the What's new popup (app_router.dart), as diagnostics_link_test.dart registers.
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

/// `/hosts?search=<serial>`: the link the asset register puts beside each device.
///
/// Pumped through the **real** `createRouter`, for the reason `diagnostics_link_test.dart` gives:
/// `/hosts` → `/hosts?search=X` is the same `GoRoute`, and only the route's `ValueKey(state.uri.query)`
/// makes go_router build a new screen (and a new bloc holding the search) rather than reuse the old one.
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

  testWidgets('opening /hosts?search=<serial> lists only that host, with the serial in the search box', (tester) async {
    final router = await pumpApp(tester, Routes.hostsSearch('ABC123'));

    expect(router.state.uri.toString(), '/hosts?search=ABC123');
    expect(find.text('alpha'), findsOneWidget);
    expect(find.text('bravo'), findsNothing);
    expect(find.widgetWithText(TextField, 'ABC123'), findsOneWidget);

    await tester.pumpWidget(const SizedBox());
  });

  testWidgets('going from /hosts to /hosts?search=<serial> filters the list again', (tester) async {
    final router = await pumpApp(tester, Routes.hosts);
    expect(find.text('alpha'), findsOneWidget);
    expect(find.text('bravo'), findsOneWidget);
    final readsBefore = hosts.reads;

    router.go(Routes.hostsSearch('xyz999'));
    await tester.pump();
    await tester.pump();

    expect(hosts.reads, readsBefore + 1, reason: 'a new screen, which is the only way the search is read again');
    expect(find.text('alpha'), findsNothing);
    expect(find.text('bravo'), findsOneWidget);
    expect(find.widgetWithText(TextField, 'xyz999'), findsOneWidget);

    await tester.pumpWidget(const SizedBox());
  });
}
