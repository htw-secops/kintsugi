import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/widgets/buttons.dart';
import 'package:kintsugi_web/data/models/patch_failure_mapper.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/domain/entities/patch_failure.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/entities/application.dart';
import 'package:kintsugi_web/domain/usecases/application_usecases.dart';
import 'package:kintsugi_web/domain/usecases/host_usecases.dart';
import 'package:kintsugi_web/domain/usecases/patch_failure_usecases.dart';
import 'package:kintsugi_web/presentation/patch_health/patch_health_model.dart';
import 'package:kintsugi_web/presentation/patch_health/patch_health_screen.dart';

HostSummary _host(
  String id,
  String name, {
  HostStatus status = HostStatus.online,
  bool? osUpdate,
  int appUpdates = 0,
  String membership = 'inUse',
}) =>
    HostSummary(
      id: id,
      hostname: name,
      serialNumber: 'SN-$id',
      operatingSystem: 'Windows 11',
      ipAddress: null,
      status: status,
      lastSeenUtc: DateTime.utc(2026, 11, 1),
      agentVersion: null,
      operatingSystemUpdateAvailable: osUpdate,
      operatingSystemLatestVersion: null,
      appUpdatesAvailableCount: appUpdates,
      unpatchedCveCount: 0,
      patchedCveCount: 0,
      removalRequested: false,
      membership: membership,
    );

PatchFailure _failure(
  String id,
  String hostId,
  String application, {
  bool os = false,
  String resolution = 'Outstanding',
  int count = 2,
}) =>
    patchFailureFromJson({
      'id': id,
      'hostId': hostId,
      'hostname': 'host-$hostId',
      'applicationName': application,
      'details': 'exit 1',
      'firstFailedUtc': '2026-11-01T02:00:00Z',
      'lastFailedUtc': '2026-11-05T02:00:00Z',
      'failureCount': count,
      'resolution': resolution,
      'hasScript': false,
      'canFix': false,
      if (os) ...{
        'isOperatingSystemUpdate': true,
        'displayName': 'Windows Update',
        'causeTitle': 'Not enough disk space',
        'causeExplanation': 'There was not enough room.',
        'suggestedFix': 'Free up space on C:.',
      },
    });

class _Failures implements PatchFailureRepository {
  _Failures(this.rows);

  final List<PatchFailure> rows;

  @override
  Future<List<PatchFailure>> list() async => rows;

  @override
  Future<ReverifyResult> reverify({String? hostId, String? applicationName}) async =>
      const ReverifyResult(checked: 0, resolved: 0);

  @override
  Future<void> dismiss(String id) async {}

  // The drafted-repair routes are not used here; repair_draft_cubit_test.dart covers them.
  @override
  dynamic noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

class _Hosts implements HostRepository {
  _Hosts(this.rows);

  final List<HostSummary> rows;

  @override
  Future<List<HostSummary>> list() async => rows;

  @override
  noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

class _Applications implements ApplicationRepository {
  final sent = <({String application, String platform, List<String> hosts})>[];

  @override
  Future<ForcedPatchRunResult> forcePatchRuns({
    required String applicationName,
    required String platform,
    required List<String> hostNames,
  }) async {
    sent.add((application: applicationName, platform: platform, hosts: hostNames));
    return ForcedPatchRunResult(requested: hostNames.length, notRequested: const []);
  }

  @override
  noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

void main() {
  group('who can be patched now', () {
    HealthItem item(HealthKind kind, String? os, {bool pending = false}) => HealthItem(
          key: 'k',
          kind: kind,
          hostId: 'h',
          hostname: 'host',
          operatingSystem: os,
          subject: 's',
          cause: 'c',
          explanation: 'e',
          suggestedFix: 'f',
          tries: 1,
          since: null,
          details: null,
          osUpdatePending: pending,
        );

    test('a Windows host failing its operating system update can', () {
      expect(item(HealthKind.osUpdate, 'Windows 11 Pro', pending: true).canPatchNow, isTrue);
    });

    test('an offline Windows host with an update waiting can, and without one cannot', () {
      expect(item(HealthKind.offline, 'Windows 11', pending: true).canPatchNow, isTrue);
      expect(item(HealthKind.offline, 'Windows 11').canPatchNow, isFalse);
    });

    test('an application failure cannot: it is repaired from Failed Updates', () {
      expect(item(HealthKind.application, 'Windows 11').canPatchNow, isFalse);
    });

    test('a Linux host can too (IP-1339), under the name Linux', () {
      expect(item(HealthKind.osUpdate, 'Ubuntu 24.04', pending: true).canPatchNow, isTrue);
      expect(item(HealthKind.offline, 'Debian GNU/Linux 12', pending: true).canPatchNow, isTrue);
      expect(item(HealthKind.offline, 'Ubuntu 24.04').canPatchNow, isFalse);
      expect(item(HealthKind.application, 'Ubuntu 24.04').canPatchNow, isFalse);
      expect(patchNowNameFor('Ubuntu 24.04'), 'Linux');
      expect(patchNowNameFor('Windows 11 Pro'), 'Windows');
    });

    test('a macOS host, or one whose system is unknown, cannot', () {
      expect(item(HealthKind.osUpdate, 'macOS 15.0', pending: true).canPatchNow, isFalse);
      expect(item(HealthKind.osUpdate, 'Darwin 24', pending: true).canPatchNow, isFalse);
      expect(item(HealthKind.osUpdate, null, pending: true).canPatchNow, isFalse);
      expect(patchNowNameFor('macOS 15.0'), isNull);
    });
  });

  group('autoResolvedToday', () {
    PatchFailure fp(String id, DateTime resolvedUtc, {String resolution = 'FalsePositiveAutoResolved'}) =>
        patchFailureFromJson({
          'id': id,
          'hostId': 'h$id',
          'hostname': 'host-$id',
          'applicationName': 'Zoom',
          'details': 'exit 1',
          'firstFailedUtc': '2026-11-01T02:00:00Z',
          'lastFailedUtc': '2026-11-05T02:00:00Z',
          'resolution': resolution,
          'resolvedUtc': resolvedUtc.toIso8601String(),
        });

    test('counts only false positives resolved on the local day', () {
      final now = DateTime(2026, 11, 16, 12);
      final failures = [
        fp('1', DateTime(2026, 11, 16, 5).toUtc()),
        fp('2', DateTime(2026, 11, 15, 23).toUtc()),
        fp('3', DateTime(2026, 11, 16, 6).toUtc(), resolution: 'PatchSucceeded'),
      ];

      expect(autoResolvedToday(failures, now), 1);
    });
  });

  group('buildHealthItems', () {
    test('an operating system failure carries the server\'s reason', () {
      final items = buildHealthItems(
        failures: [_failure('f1', 'h1', 'Windows', os: true)],
        hosts: [_host('h1', 'host-h1')],
      );

      expect(items, hasLength(1));
      expect(items.single.kind, HealthKind.osUpdate);
      expect(items.single.subject, 'Windows Update');
      expect(items.single.cause, 'Not enough disk space');
      expect(items.single.suggestedFix, 'Free up space on C:.');
      expect(items.single.tries, 2);
    });

    test('an application failure gets an honest generic reason', () {
      final items = buildHealthItems(
        failures: [_failure('f1', 'h1', 'Slack')],
        hosts: [_host('h1', 'host-h1')],
      );

      expect(items.single.kind, HealthKind.application);
      expect(items.single.cause, 'The upgrade script failed');
    });

    test('a settled failure is not listed', () {
      final items = buildHealthItems(
        failures: [_failure('f1', 'h1', 'Slack', resolution: 'Dismissed')],
        hosts: [_host('h1', 'host-h1')],
      );

      expect(items, isEmpty);
    });

    test('an offline host with updates waiting is listed, and an online one is not', () {
      final items = buildHealthItems(
        failures: const [],
        hosts: [
          _host('h1', 'asleep', status: HostStatus.offline, osUpdate: true),
          _host('h2', 'fine', osUpdate: true),
          _host('h3', 'gone-and-current', status: HostStatus.offline, osUpdate: false),
        ],
      );

      expect(items.map((i) => i.hostname), ['asleep']);
      expect(items.single.kind, HealthKind.offline);
    });

    test('IT stock waiting for a wipe or disposal is left out of the fleet and the rows; ready stock is not (IP-1343)', () {
      final hosts = [
        _host('h1', 'wipe-me', status: HostStatus.offline, osUpdate: true, membership: 'stockRetiring'),
        _host('h2', 'ready', status: HostStatus.offline, osUpdate: true, membership: 'stockReady'),
        _host('h3', 'mine', status: HostStatus.offline, osUpdate: true),
      ];

      expect(endUserDevices(hosts).map((h) => h.hostname), ['ready', 'mine']);
      expect(buildHealthItems(failures: const [], hosts: hosts).map((i) => i.hostname), ['ready', 'mine']);
    });

    test('a host already listed for an OS failure is not listed again as offline', () {
      final items = buildHealthItems(
        failures: [_failure('f1', 'h1', 'Windows', os: true)],
        hosts: [_host('h1', 'host-h1', status: HostStatus.offline, osUpdate: true)],
      );

      expect(items, hasLength(1));
      expect(items.single.kind, HealthKind.osUpdate);
    });

    test('the worst come first: operating system, then applications, then offline', () {
      final items = buildHealthItems(
        failures: [_failure('a', 'h2', 'Slack'), _failure('o', 'h1', 'Windows', os: true)],
        hosts: [
          _host('h1', 'host-h1'),
          _host('h2', 'host-h2'),
          _host('h3', 'asleep', status: HostStatus.offline, appUpdates: 1),
        ],
      );

      expect(items.map((i) => i.kind), [HealthKind.osUpdate, HealthKind.application, HealthKind.offline]);
    });

    test('a host failing twice counts once among the hosts needing attention', () {
      final items = buildHealthItems(
        failures: [_failure('a', 'h1', 'Slack'), _failure('o', 'h1', 'Windows', os: true)],
        hosts: [_host('h1', 'host-h1')],
      );

      expect(items, hasLength(2));
      expect(hostsNeedingAttention(items), 1);
    });
  });

  group('grouping by problem', () {
    final now = DateTime.utc(2026, 12, 2, 12);

    HealthItem item(String host, String cause, {HealthKind kind = HealthKind.osUpdate, int tries = 1, DateTime? since, String subject = 'Windows Update'}) =>
        HealthItem(
          key: '$host-$cause',
          kind: kind,
          hostId: host,
          hostname: host,
          operatingSystem: 'Windows 11',
          subject: subject,
          cause: cause,
          explanation: 'e',
          suggestedFix: 'f',
          tries: tries,
          since: since ?? now.subtract(const Duration(days: 10)),
          details: null,
        );

    test('hosts failing for the same reason are one group, counted once per host', () {
      final groups = buildProblemGroups([
        item('a', 'Disk full', tries: 2),
        item('b', 'Disk full', tries: 5),
        item('c', 'Files damaged'),
      ], fleetSize: 100, now: now);

      expect(groups, hasLength(2));
      expect(groups.first.cause, 'Disk full');
      expect(groups.first.hostCount, 2);
      expect(groups.first.items.first.hostId, 'b', reason: 'most tries first');
    });

    test('an application and the operating system with the same cause are different problems', () {
      final groups = buildProblemGroups([
        item('a', 'Not enough disk space'),
        item('b', 'Not enough disk space', kind: HealthKind.application, subject: 'Slack'),
      ], fleetSize: 100, now: now);

      expect(groups, hasLength(2));
    });

    test('an offline host is not a failure and is left out', () {
      final groups = buildProblemGroups([item('a', 'Offline or asleep', kind: HealthKind.offline)], fleetSize: 10, now: now);

      expect(groups, isEmpty);
    });

    test('priority follows the share of the fleet and the new failures in a day', () {
      expect(problemPriority(hostCount: 10, fleetSize: 100, newIn24Hours: 0), ProblemPriority.critical);
      expect(problemPriority(hostCount: 9, fleetSize: 100, newIn24Hours: 0), ProblemPriority.high);
      expect(problemPriority(hostCount: 3, fleetSize: 100, newIn24Hours: 0), ProblemPriority.high);
      expect(problemPriority(hostCount: 2, fleetSize: 100, newIn24Hours: 0), ProblemPriority.medium);
      expect(problemPriority(hostCount: 2, fleetSize: 100, newIn24Hours: 5), ProblemPriority.high);
      expect(problemPriority(hostCount: 2, fleetSize: 100, newIn24Hours: 20), ProblemPriority.critical);
      expect(problemPriority(hostCount: 1, fleetSize: 0, newIn24Hours: 0), ProblemPriority.medium, reason: 'no fleet, no share');
    });

    test('the groups are ranked by priority, then by hosts, then by age', () {
      final groups = buildProblemGroups([
        for (var i = 0; i < 12; i++) item('big$i', 'Big'),
        item('s1', 'Small'),
        item('n1', 'New', since: now.subtract(const Duration(hours: 2))),
      ], fleetSize: 100, now: now);

      expect(groups.map((g) => g.cause), ['Big', 'Small', 'New']);
      expect(groups.last.newIn24Hours, 1);
      expect(groups.first.oldestSince, now.subtract(const Duration(days: 10)));
    });
  });

  group('the screen', () {
    late _Applications applications;

    setUp(() => applications = _Applications());
    tearDown(() => locator.reset());

    Future<void> pumpScreen(WidgetTester tester) async {
      locator
        ..registerSingleton(RequestForcedPatchRuns(applications))
        ..registerSingleton(GetPatchFailures(_Failures([
          _failure('o', 'h1', 'Windows', os: true),
          _failure('a', 'h2', 'Slack'),
        ])))
        ..registerSingleton(GetHosts(_Hosts([
          _host('h1', 'host-h1'),
          _host('h2', 'host-h2'),
          _host('h3', 'asleep-host', status: HostStatus.offline, osUpdate: true),
        ])));

      tester.view.physicalSize = const Size(1500, 1200);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.reset);

      await tester.pumpWidget(
        MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: PatchHealthScreen())),
      );
      await tester.pumpAndSettle();
    }

    testWidgets('lists the failing hosts with the reason, and the tabs count them', (tester) async {
      await pumpScreen(tester);

      expect(find.text('host-h1'), findsOneWidget);
      expect(find.text('host-h2'), findsOneWidget);
      expect(find.text('asleep-host'), findsOneWidget);
      expect(find.text('NOT ENOUGH DISK SPACE'), findsOneWidget);
      expect(find.text('ALL (3)'), findsOneWidget);
      expect(find.text('OPERATING SYSTEM (1)'), findsOneWidget);
      expect(find.text('OFFLINE (1)'), findsOneWidget);
    });

    testWidgets('a tab leaves only its kind', (tester) async {
      await pumpScreen(tester);

      await tester.tap(find.text('OFFLINE (1)'));
      await tester.pumpAndSettle();

      expect(find.text('asleep-host'), findsOneWidget);
      expect(find.text('host-h1'), findsNothing);
    });

    testWidgets('a row opens to its explanation and what to do', (tester) async {
      await pumpScreen(tester);

      await tester.tap(find.byTooltip('Show the details').first);
      await tester.pumpAndSettle();

      expect(find.text('There was not enough room.'), findsOneWidget);
      expect(find.text('Open in Failed Updates'), findsOneWidget);
    });

    testWidgets('Select all then Patch selected asks to confirm, then sends one instruction per host', (tester) async {
      await pumpScreen(tester);

      await tester.tap(find.text('Select all'));
      await tester.pumpAndSettle();
      expect(find.text('Patch selected (2)'), findsOneWidget, reason: 'the offline Windows host and the failing one');

      await tester.tap(find.text('Patch selected (2)'));
      await tester.pumpAndSettle();
      expect(find.textContaining('5-minute'), findsOneWidget);
      expect(applications.sent, isEmpty, reason: 'nothing is sent until it is confirmed');

      await tester.tap(find.widgetWithText(PrimaryButton, 'Patch 2 hosts now'));
      await tester.pumpAndSettle();

      expect(applications.sent, hasLength(1));
      expect(applications.sent.single.application, 'Windows');
      expect(applications.sent.single.platform, 'Windows');
      expect(applications.sent.single.hosts, unorderedEquals(['host-h1', 'asleep-host']));
      expect(find.textContaining('Patch now sent to 2 hosts'), findsOneWidget);
    });

    testWidgets('cancelling the dialog sends nothing', (tester) async {
      await pumpScreen(tester);

      await tester.tap(find.byTooltip('Patch now').first);
      await tester.pumpAndSettle();
      await tester.tap(find.text('Cancel'));
      await tester.pumpAndSettle();

      expect(applications.sent, isEmpty);
    });

    testWidgets('an application failure has no checkbox to tick and no Patch now', (tester) async {
      await pumpScreen(tester);

      final checkboxes = tester.widgetList<Checkbox>(find.byType(Checkbox)).toList();
      // Select all, then one per row: operating system, application, offline.
      expect(checkboxes, hasLength(4));
      expect(checkboxes[2].onChanged, isNull, reason: 'the Slack failure');
      expect(find.byTooltip('Patch now'), findsNWidgets(2));
    });

    testWidgets('the By problem tab groups the failing hosts, and a group opens to its hosts', (tester) async {
      await pumpScreen(tester);

      expect(find.text('BY PROBLEM (2)'), findsOneWidget);
      await tester.tap(find.text('BY PROBLEM (2)'));
      await tester.pumpAndSettle();

      expect(find.text('Not enough disk space'), findsOneWidget);
      expect(find.text('CRITICAL'), findsWidgets, reason: 'one host in a fleet of three is a third of it');
      expect(find.text('asleep-host'), findsNothing, reason: 'offline is not a failure');
      expect(find.text('host-h1'), findsNothing, reason: 'hosts show only when the group is opened');

      await tester.tap(find.byTooltip('Show the hosts').first);
      await tester.pumpAndSettle();
      expect(find.textContaining('host-'), findsWidgets);
      expect(find.widgetWithText(PrimaryButton, 'Patch 1 now'), findsOneWidget);
    });
  });
}
