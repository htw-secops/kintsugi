import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/platform/time_zone.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/host_activity_mapper.dart';
import 'package:kintsugi_web/data/models/host_mapper.dart';
import 'package:kintsugi_web/data/repositories/server_patching_repository_impl.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/domain/entities/host_activity.dart';
import 'package:kintsugi_web/presentation/hosts/hosts_format.dart';
import 'package:kintsugi_web/domain/entities/security_agent_install.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/host_usecases.dart';
import 'package:kintsugi_web/presentation/hosts/host_details_panel.dart';
import 'package:kintsugi_web/presentation/hosts/host_server_patching.dart';

/// IP-1130: a server's patch mode, window and Do now, in the Hosts page's details panel and the Servers view's Mode cell.
class _Patching implements ServerPatchingRepository {
  final modes = <(String, ServerPatchMode, ServerPatchWindow?)>[];
  final runs = <String>[];
  ApiException? fail;

  @override
  Future<void> setMode(String hostId, ServerPatchMode mode, {ServerPatchWindow? window}) async {
    if (fail != null) throw fail!;
    modes.add((hostId, mode, window));
  }

  @override
  Future<void> requestRun(String hostId) async {
    if (fail != null) throw fail!;
    runs.add(hostId);
  }
}

class _Zone implements TimeZoneSource {
  const _Zone(this.ianaName);

  @override
  final String? ianaName;
}

class _NoInstalls implements SecurityAgentInstallRepository {
  @override
  Future<List<SecurityAgentInstall>> forHost(String hostId) async => const [];
}

HostSummary _host({
  HostRole role = HostRole.server,
  ServerPatchMode mode = ServerPatchMode.manual,
  ServerPatchWindow? window,
  bool pending = false,
  bool inMaintenance = false,
  DateTime? lastPatched,
}) =>
    HostSummary(
      id: 'h1',
      hostname: 'srv-01',
      serialNumber: 'SER-1',
      operatingSystem: 'Windows Server 2022',
      ipAddress: null,
      status: HostStatus.online,
      lastSeenUtc: null,
      agentVersion: null,
      operatingSystemUpdateAvailable: null,
      operatingSystemLatestVersion: null,
      appUpdatesAvailableCount: 0,
      unpatchedCveCount: 0,
      patchedCveCount: 0,
      removalRequested: false,
      role: role,
      patchMode: mode,
      patchWindow: window,
      patchRunPending: pending,
      inMaintenance: inMaintenance,
      lastServerRunFinishedUtc: lastPatched,
    );

const _sunday = ServerPatchWindow(day: DateTime.sunday, start: '22:00', hours: 2, timeZone: 'Australia/Sydney');

Future<_Patching> _pump(WidgetTester tester, Widget child, {String? zone = 'Australia/Sydney'}) async {
  final patching = _Patching();
  locator
    ..registerSingleton(ServerPatching(patching))
    ..registerSingleton<TimeZoneSource>(_Zone(zone))
    ..registerSingleton(GetHostSecurityAgentInstalls(_NoInstalls()));
  tester.view.physicalSize = const Size(900, 2400);
  tester.view.devicePixelRatio = 1;
  addTearDown(tester.view.reset);
  await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: Scaffold(body: child)));
  await tester.pumpAndSettle();
  return patching;
}

Future<void> _pick(WidgetTester tester, Key dropdown, String item) async {
  await tester.tap(find.byKey(dropdown));
  await tester.pumpAndSettle();
  await tester.tap(find.text(item).last);
  await tester.pumpAndSettle();
}

void main() {
  tearDown(() => locator.reset());

  group('mapper', () {
    test('reads the mode by name, and anything it does not know as Manual', () {
      Map<String, dynamic> json(Object? mode) => {'id': 'h1', 'patchMode': mode};

      expect(hostFromJson(json('Anytime')).patchMode, ServerPatchMode.anytime);
      expect(hostFromJson(json('Window')).patchMode, ServerPatchMode.window);
      expect(hostFromJson(json('Manual')).patchMode, ServerPatchMode.manual);
      expect(hostFromJson(json('Hourly')).patchMode, ServerPatchMode.manual);
      expect(hostFromJson(json(null)).patchMode, ServerPatchMode.manual);
      expect(hostFromJson({'id': 'h1'}).patchMode, ServerPatchMode.manual);
    });

    test('reads the window, Do now and Last patched', () {
      final host = hostFromJson({
        'id': 'h1',
        'patchMode': 'Window',
        'patchWindow': {'day': 'Sunday', 'start': '22:00', 'hours': 2, 'timeZone': 'Australia/Sydney'},
        'patchRunRequestedUtc': '2026-12-10T03:00:00Z',
        'patchRunPending': true,
        'lastServerRunFinishedUtc': '2026-12-09T12:30:00Z',
      });

      expect(host.patchWindow, _sunday);
      expect(host.patchRunPending, isTrue);
      expect(host.patchRunRequestedUtc!.toUtc(), DateTime.utc(2026, 12, 10, 3));
      expect(host.lastServerRunFinishedUtc!.toUtc(), DateTime.utc(2026, 12, 9, 12, 30));
    });

    // IP-1131: the boot time behind the Servers view's uptime; absent is unknown.
    test('reads the boot time, and absent is unknown', () {
      expect(hostFromJson({'id': 'h1', 'lastBootUtc': '2026-12-10T05:00:00Z'}).lastBootUtc!.toUtc(), DateTime.utc(2026, 12, 10, 5));
      expect(hostFromJson({'id': 'h1'}).lastBootUtc, isNull);
    });

    test('says uptime in minutes, hours or days, and unknown before a boot time is reported', () {
      final now = DateTime.utc(2026, 12, 10, 6);
      expect(serverUptimeText(null, now: now), 'Uptime unknown');
      expect(serverUptimeText(now.subtract(const Duration(seconds: 20)), now: now), 'Up less than a minute');
      expect(serverUptimeText(now.subtract(const Duration(minutes: 1)), now: now), 'Up 1 minute');
      expect(serverUptimeText(now.subtract(const Duration(minutes: 12)), now: now), 'Up 12 minutes');
      expect(serverUptimeText(now.subtract(const Duration(hours: 5, minutes: 59)), now: now), 'Up 5 hours');
      expect(serverUptimeText(now.subtract(const Duration(days: 1, hours: 2)), now: now), 'Up 1 day');
      expect(serverUptimeText(now.subtract(const Duration(days: 40)), now: now), 'Up 40 days');
    });

    test('reads a malformed window as none, and an older server as no Do now', () {
      expect(serverPatchWindowFromJson({'day': 'Funday', 'start': '22:00', 'hours': 2, 'timeZone': 'UTC'}), isNull);
      expect(serverPatchWindowFromJson({'day': 'Sunday', 'start': '10pm', 'hours': 2, 'timeZone': 'UTC'}), isNull);
      expect(serverPatchWindowFromJson({'day': 'Sunday', 'start': '22:00', 'timeZone': 'UTC'}), isNull);
      final old = hostFromJson({'id': 'h1'});
      expect(old.patchWindow, isNull);
      expect(old.patchRunPending, isFalse);
    });

    test('writes the mode by name, and the window only for Window mode', () {
      expect(serverPatchModeToJson(ServerPatchMode.window, _sunday), {
        'mode': 'Window',
        'window': {'day': 'Sunday', 'start': '22:00', 'hours': 2, 'timeZone': 'Australia/Sydney'},
      });
      expect(serverPatchModeToJson(ServerPatchMode.manual, _sunday), {'mode': 'Manual'});
      expect(serverPatchModeToJson(ServerPatchMode.anytime, null), {'mode': 'Anytime'});
    });

    test('reads the Do now timeline event', () {
      expect(hostEventKindFromJson('ServerPatchRunRequested'), HostEventKind.serverPatchRunRequested);
    });
  });

  group('Mode cell', () {
    testWidgets('shows the mode, the window, Last patched and a waiting Do now', (tester) async {
      await _pump(
        tester,
        ServerPatchModeCell(
          host: _host(mode: ServerPatchMode.window, window: _sunday, pending: true, lastPatched: DateTime.now().subtract(const Duration(days: 3))),
        ),
      );

      expect(find.text('Maintenance window'), findsOneWidget);
      expect(find.text('Sun 22:00, 2 h'), findsOneWidget);
      expect(find.text('Last patched 3 days ago'), findsOneWidget);
      expect(find.text('DO NOW REQUESTED'), findsOneWidget);
    });

    testWidgets('says when Kintsugi has never patched it', (tester) async {
      await _pump(tester, ServerPatchModeCell(host: _host()));

      expect(find.text('Manual'), findsOneWidget);
      expect(find.text('Never patched by Kintsugi'), findsOneWidget);
      expect(find.text('DO NOW REQUESTED'), findsNothing);
    });
  });

  group('details panel', () {
    testWidgets('a server has a Patching section, and an end-user device has none', (tester) async {
      await _pump(tester, HostDetailsPanel(host: _host()));
      expect(find.text('PATCHING'), findsOneWidget);
      expect(find.byKey(const Key('patch-mode-picker')), findsOneWidget);

      await tester.pumpWidget(const SizedBox());
      await locator.reset();
      await _pump(tester, HostDetailsPanel(host: _host(role: HostRole.endUserDevice)));
      expect(find.text('PATCHING'), findsNothing);
      expect(find.byKey(const Key('patch-mode-picker')), findsNothing);
    });

    testWidgets('Do now asks first, says when it happens, then shows it waiting', (tester) async {
      final patching = await _pump(tester, ServerPatchingControls(host: _host()));

      await tester.tap(find.byKey(const Key('patch-do-now')));
      await tester.pumpAndSettle();
      expect(find.textContaining('next check-in, within the hour'), findsOneWidget);
      expect(find.textContaining('restarts if an update needs it'), findsOneWidget);

      await tester.tap(find.byKey(const Key('patch-do-now-cancel')));
      await tester.pumpAndSettle();
      expect(patching.runs, isEmpty);

      await tester.tap(find.byKey(const Key('patch-do-now')));
      await tester.pumpAndSettle();
      await tester.tap(find.byKey(const Key('patch-do-now-confirm')));
      await tester.pumpAndSettle();

      expect(patching.runs, ['h1']);
      expect(find.byKey(const Key('patch-do-now-pending')), findsOneWidget);
      // One at a time: the button waits until the run is reported.
      expect(tester.widget<OutlinedButton>(find.descendant(of: find.byKey(const Key('patch-do-now')), matching: find.byType(OutlinedButton))).onPressed, isNull);
    });

    testWidgets('Anytime has no Do now, and maintenance mode holds it', (tester) async {
      await _pump(tester, ServerPatchingControls(host: _host(mode: ServerPatchMode.anytime)));
      expect(find.byKey(const Key('patch-do-now')), findsNothing);

      await tester.pumpWidget(const SizedBox());
      await locator.reset();
      await _pump(tester, ServerPatchingControls(host: _host(inMaintenance: true)));
      expect(find.textContaining('Maintenance mode is on'), findsOneWidget);
      expect(tester.widget<OutlinedButton>(find.descendant(of: find.byKey(const Key('patch-do-now')), matching: find.byType(OutlinedButton))).onPressed, isNull);
    });

    testWidgets('Window mode shows the editor, and saves the window with the browser\'s time zone', (tester) async {
      final patching = await _pump(tester, ServerPatchingControls(host: _host()));
      expect(find.byKey(const Key('patch-window-day')), findsNothing);

      await _pick(tester, const Key('patch-mode-picker'), 'Maintenance window');
      expect(find.byKey(const Key('patch-window-day')), findsOneWidget);
      expect(find.textContaining('In Australia/Sydney'), findsOneWidget);

      await _pick(tester, const Key('patch-window-day'), 'Saturday');
      await _pick(tester, const Key('patch-window-start'), '23:30');
      await _pick(tester, const Key('patch-window-hours'), '3 hours');
      await tester.tap(find.byKey(const Key('patch-mode-save')));
      await tester.pumpAndSettle();

      expect(patching.modes, [
        ('h1', ServerPatchMode.window, const ServerPatchWindow(day: DateTime.saturday, start: '23:30', hours: 3, timeZone: 'Australia/Sydney')),
      ]);
      // Saved, so Do now is offered for Window mode too.
      expect(find.byKey(const Key('patch-do-now')), findsOneWidget);
    });

    testWidgets('a browser that names no time zone cannot save a window', (tester) async {
      final patching = await _pump(tester, ServerPatchingControls(host: _host()), zone: null);

      await _pick(tester, const Key('patch-mode-picker'), 'Maintenance window');
      await tester.tap(find.byKey(const Key('patch-mode-save')));
      await tester.pumpAndSettle();

      expect(patching.modes, isEmpty);
      expect(find.textContaining("didn't say which time zone"), findsWidgets);
    });

    testWidgets('Anytime saves no window, and hides Do now once saved', (tester) async {
      final patching = await _pump(tester, ServerPatchingControls(host: _host()));

      await _pick(tester, const Key('patch-mode-picker'), 'Anytime');
      await tester.tap(find.byKey(const Key('patch-mode-save')));
      await tester.pumpAndSettle();

      expect(patching.modes, [('h1', ServerPatchMode.anytime, null)]);
      expect(find.byKey(const Key('patch-do-now')), findsNothing);
    });
  });
}
