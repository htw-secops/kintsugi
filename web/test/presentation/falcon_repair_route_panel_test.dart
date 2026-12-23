import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/falcon_repair_route_mapper.dart';
import 'package:kintsugi_web/domain/entities/falcon_repair_route.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/falcon_repair_route_usecases.dart';
import 'package:kintsugi_web/presentation/autonomy/falcon_repair_route_panel.dart';

/// The device page's CrowdStrike repair route panel against a stand-in for `/api/admin/hosts/{id}/falcon-repair-route`.
class _Routes implements FalconRepairRouteRepository {
  _Routes(this.current);

  FalconRepairStatus current;
  final started = <String>[];
  final cancelled = <String>[];
  final closed = <String>[];
  ApiException? refuse;

  @override
  Future<FalconRepairStatus> status(String hostId) async => current;

  @override
  Future<FalconRepairRoute> start(String hostId) async {
    if (refuse case final error?) throw error;
    started.add(hostId);
    final route = falconRepairRouteFromJson(_routeJson('Requested', open: true));
    current = FalconRepairStatus(blocked: true, canStart: false, route: route);
    return route;
  }

  @override
  Future<FalconRepairRoute> cancel(String hostId) async {
    cancelled.add(hostId);
    final route = falconRepairRouteFromJson(_routeJson('Failed', open: true));
    current = FalconRepairStatus(blocked: true, canStart: false, route: route);
    return route;
  }

  @override
  Future<FalconRepairRoute> close(String hostId) async {
    closed.add(hostId);
    final route = falconRepairRouteFromJson({..._routeJson('Failed', open: false), 'closedBy': 'sara@example.com', 'closedAtUtc': '2026-12-23T00:00:00+00:00'});
    current = FalconRepairStatus(blocked: false, canStart: false, route: route);
    return route;
  }

  @override
  Future<FalconRepairScopes> scopes() async => const FalconRepairScopes(required: ['Host groups: Write', 'Sensor update policies: Write']);
}

Map<String, dynamic> _routeJson(String state, {bool open = true, String? error}) => {
      'id': 'r1',
      'state': state,
      'lastError': error,
      'requestedAtUtc': '2026-12-22T00:00:00+00:00',
      'stateChangedAtUtc': '2026-12-22T00:05:00+00:00',
      'open': open,
      'requestedBy': 'sara@example.com',
    };

void main() {
  late _Routes routes;

  tearDown(() => locator.reset());

  Future<void> pump(WidgetTester tester, FalconRepairStatus status) async {
    routes = _Routes(status);
    locator
      ..registerSingleton(GetFalconRepairStatus(routes))
      ..registerSingleton(StartFalconRepairRoute(routes))
      ..registerSingleton(CancelFalconRepairRoute(routes))
      ..registerSingleton(CloseFalconRepairRoute(routes))
      ..registerSingleton(GetFalconRepairScopes(routes));
    tester.view.physicalSize = const Size(1200, 1600);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: FalconRepairRoutePanel(hostId: 'h1'))));
    await tester.pumpAndSettle();
  }

  test('reads the DTOs by name, an unknown state reading as the first', () {
    final route = falconRepairRouteFromJson(_routeJson('ProtectionOff', error: 'x'));
    expect(route.state, FalconRepairRouteState.protectionOff);
    expect(route.lastError, 'x');
    expect(falconRepairRouteFromJson(_routeJson('SomethingNew')).state, FalconRepairRouteState.requested);
    final status = falconRepairStatusFromJson({'blocked': true, 'canStart': true, 'whyNot': null, 'route': null});
    expect((status.blocked, status.canStart, status.route), (true, true, null));
    expect(falconRepairScopesFromJson({'required': ['a', 'b'], 'lastScopeProblem': 'c'}).required, ['a', 'b']);
  });

  testWidgets('a PC that is not blocked and has no route shows nothing', (tester) async {
    await pump(tester, const FalconRepairStatus(blocked: false, canStart: false));
    expect(find.text('Repair blocked by CrowdStrike'), findsNothing);
    expect(find.text('Remove CrowdStrike for the repair'), findsNothing);
  });

  testWidgets('a blocked PC offers the button, and only the confirm dialog\'s yes starts a route', (tester) async {
    await pump(tester, const FalconRepairStatus(blocked: true, canStart: true));
    expect(find.text('Repair blocked by CrowdStrike'), findsOneWidget);

    await tester.tap(find.text('Remove CrowdStrike for the repair'));
    await tester.pumpAndSettle();
    expect(find.text(falconRepairConfirmText), findsOneWidget);
    expect(falconRepairConfirmText, contains('usually 2–4 hours'));
    expect(falconRepairConfirmText, contains('puts it back automatically'));

    await tester.tap(find.text('Cancel'));
    await tester.pumpAndSettle();
    expect(routes.started, isEmpty, reason: 'Cancel starts nothing');

    await tester.tap(find.text('Remove CrowdStrike for the repair'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Remove CrowdStrike'));
    await tester.pumpAndSettle();
    expect(routes.started, ['h1']);
    expect(find.text('CrowdStrike repair route'), findsOneWidget);
    expect(find.text('Requested'), findsOneWidget);
    expect(find.text('Remove CrowdStrike for the repair'), findsNothing, reason: 'one open route per PC');
  });

  testWidgets('the server\'s refusal is shown in its own words', (tester) async {
    await pump(tester, const FalconRepairStatus(blocked: true, canStart: true));
    routes.refuse = const ApiException('3 repair routes are already running across the fleet. Wait for one to finish.');
    await tester.tap(find.text('Remove CrowdStrike for the repair'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Remove CrowdStrike'));
    await tester.pumpAndSettle();
    expect(find.textContaining('3 repair routes are already running'), findsOneWidget);
  });

  testWidgets('an open route shows its step and a failed one its last error', (tester) async {
    final failed = falconRepairRouteFromJson(_routeJson('Failed', open: false, error: 'Falcon did not report the temporary policy applied within an hour.'));
    await pump(tester, FalconRepairStatus(blocked: false, canStart: false, route: failed));
    expect(find.text('Failed'), findsOneWidget);
    expect(find.textContaining('within an hour'), findsOneWidget);
    expect(find.text('Started by sara@example.com.'), findsOneWidget);
  });

  testWidgets('an open route can be cancelled, only through its confirm dialog, and a stopped one cannot', (tester) async {
    final open = falconRepairRouteFromJson(_routeJson('ProtectionOff'));
    await pump(tester, FalconRepairStatus(blocked: true, canStart: false, route: open));

    await tester.tap(find.text('Cancel route'));
    await tester.pumpAndSettle();
    expect(find.text(falconRepairCancelText), findsOneWidget);
    await tester.tap(find.text('Keep going'));
    await tester.pumpAndSettle();
    expect(routes.cancelled, isEmpty);

    await tester.tap(find.text('Cancel route'));
    await tester.pumpAndSettle();
    await tester.tap(find.descendant(of: find.byType(AlertDialog), matching: find.text('Cancel route')));
    await tester.pumpAndSettle();
    expect(routes.cancelled, ['h1']);
    expect(find.text('Cancel route'), findsNothing, reason: 'it has stopped and is finishing by itself');
  });

  testWidgets('a failed route that can never finish is closed by hand, through a dialog that says CrowdStrike may still be missing', (tester) async {
    final failed = falconRepairRouteFromJson({..._routeJson('Failed', error: 'CrowdStrike\'s reinstall failed.'), 'canClose': true});
    await pump(tester, FalconRepairStatus(blocked: true, canStart: false, route: failed));
    expect(find.text('Cancel route'), findsNothing, reason: 'it has already stopped');

    await tester.tap(find.text('Close route'));
    await tester.pumpAndSettle();
    expect(find.text(falconRepairCloseText), findsOneWidget);
    expect(falconRepairCloseText, contains('CrowdStrike may still be missing from that PC'));
    await tester.tap(find.text('Keep it open'));
    await tester.pumpAndSettle();
    expect(routes.closed, isEmpty);

    await tester.tap(find.text('Close route'));
    await tester.pumpAndSettle();
    await tester.tap(find.descendant(of: find.byType(AlertDialog), matching: find.text('Close route')));
    await tester.pumpAndSettle();
    expect(routes.closed, ['h1']);
    expect(find.textContaining('Closed by sara@example.com'), findsOneWidget);
    expect(find.text('Close route'), findsNothing);
  });

  testWidgets('a route that cannot be closed yet offers no close button', (tester) async {
    final failed = falconRepairRouteFromJson(_routeJson('Failed'));
    await pump(tester, FalconRepairStatus(blocked: true, canStart: false, route: failed));
    expect(find.text('Close route'), findsNothing);
  });

  testWidgets('the Falcon settings note names both scopes', (tester) async {
    routes = _Routes(const FalconRepairStatus(blocked: false, canStart: false));
    locator.registerSingleton(GetFalconRepairScopes(routes));
    await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: FalconRepairScopeNote())));
    await tester.pumpAndSettle();
    expect(find.textContaining('"Host groups: Write" and "Sensor update policies: Write"'), findsOneWidget);
  });
}
