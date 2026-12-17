import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/host_activity_mapper.dart';
import 'package:kintsugi_web/data/models/update_history_mapper.dart';
import 'package:kintsugi_web/domain/entities/application.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/host_activity.dart';
import 'package:kintsugi_web/domain/entities/update_history.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/application_usecases.dart';
import 'package:kintsugi_web/domain/usecases/host_activity_usecases.dart';
import 'package:kintsugi_web/presentation/host_activity/host_activity_screen.dart';
import 'package:kintsugi_web/presentation/host_activity/os_failure_card.dart';

/// As `GetHostActivityQueryHandler.FeatureUpgradeRow` sends it.
const _featureUpgrade = <String, dynamic>{
  'name': 'Windows',
  'kind': 'FeatureUpgrade',
  'currentVersion': 'Windows 11 Pro 25H2 (26200)',
  'availableVersion': 'Windows 11, version 26H2',
  'failed': false,
  'note': 'The ordinary Windows updates waiting go in first.',
  'installing': false,
};

Map<String, dynamic> _json({
  String os = 'Windows 11 Pro 26H2 (26300)',
  List<Map<String, dynamic>>? events,
  List<Map<String, dynamic>>? pending,
  List<Map<String, dynamic>>? failures,
  int retention = 6,
  String? restartSince,
}) =>
    {
      'hostId': 'h1',
      'hostname': 'BNN-ZO2',
      'operatingSystem': os,
      'agentVersion': '0.12.5',
      'lastLoggedInUser': 'alice.smith',
      'status': 'Online',
      'lastSeenUtc': '2026-11-05T01:00:00Z',
      'retentionMonths': retention,
      if (restartSince != null) ...{
        'restartRequiredSinceUtc': restartSince,
        'restartRequiredBecause': 'linux-image-6.8.0-52-generic',
      },
      'events': events ??
          [
            {
              'id': 'e3',
              'occurredUtc': '2026-11-05T02:00:00Z',
              'kind': 'PatchFailed',
              'subject': 'Windows',
              'detail': 'ERROR 0x80070643 installing KB5044321',
              'count': 2,
            },
            {
              'id': 'e2',
              'occurredUtc': '2026-11-04T09:05:00Z',
              'kind': 'PatchNowRequested',
              'subject': 'Windows',
              'actor': 'david@example.com',
              'count': 1,
            },
            {
              'id': 'e1',
              'occurredUtc': '2026-11-03T10:00:00Z',
              'kind': 'ApplicationPatched',
              'subject': 'Firefox',
              'fromVersion': '131.0',
              'toVersion': '132.0',
              'count': 1,
            },
          ],
      'pendingUpdates': pending ??
          [
            {'name': 'Windows', 'kind': 'OperatingSystem', 'currentVersion': 'Windows 11 Pro', 'availableVersion': '26300.1742', 'failed': true},
            {'name': 'Firefox', 'kind': 'Application', 'currentVersion': '131.0', 'failed': false},
          ],
      'openFailures': failures ??
          [
            {
              'id': 'f1',
              'hostId': 'h1',
              'hostname': 'BNN-ZO2',
              'applicationName': 'Windows',
              'details': 'ERROR 0x80070643',
              'firstFailedUtc': '2026-11-04T02:00:00Z',
              'lastFailedUtc': '2026-11-05T02:00:00Z',
              'failureCount': 2,
              'resolution': 'Outstanding',
              'isOperatingSystemUpdate': true,
              'causeTitle': 'Windows Update error 0x80070643',
              'causeExplanation': 'The update service could not finish installing.',
              'suggestedFix': 'Restart the Windows Update service.',
            },
          ],
      'patchedLast30Days': 1,
      'lastPatchedUtc': '2026-11-03T10:00:00Z',
    };

class _Activity implements HostActivityRepository {
  _Activity(this.json);

  Map<String, dynamic> json;
  final retentionSet = <int>[];

  @override
  Future<HostActivity> get(String hostId) async => hostActivityFromJson(json);

  @override
  Future<int> setRetention(int months) async {
    retentionSet.add(months);
    json = {...json, 'retentionMonths': months};
    return months;
  }
}

class _History implements UpdateHistoryRepository {
  _History(this.history);

  final UpdateHistory history;

  @override
  Future<UpdateHistory> get(String hostId) async => history;
}

class _Applications implements ApplicationRepository {
  final sent = <List<String>>[];

  @override
  Future<ForcedPatchRunResult> forcePatchRuns({
    required String applicationName,
    required String platform,
    required List<String> hostNames,
  }) async {
    sent.add(hostNames);
    return ForcedPatchRunResult(requested: hostNames.length, notRequested: const []);
  }

  @override
  noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

void main() {
  group('the mapper', () {
    test('reads events, pending updates and open failures', () {
      final data = hostActivityFromJson(_json());

      expect(data.hostname, 'BNN-ZO2');
      expect(data.status, HostStatus.online);
      expect(data.events.map((e) => e.kind), [
        HostEventKind.patchFailed,
        HostEventKind.patchNowRequested,
        HostEventKind.applicationPatched,
      ]);
      expect(data.events[1].actor, 'david@example.com');
      expect(data.pendingUpdates.first.isOperatingSystem, isTrue);
      expect(data.openFailures.single.causeTitle, 'Windows Update error 0x80070643');
      expect(data.failedTries, 2);
    });

    test('reads a feature upgrade apart from the Windows updates Patch now installs', () {
      final update = pendingUpdateFromJson(_featureUpgrade);

      expect(update.isFeatureUpgrade, isTrue);
      expect(update.isOperatingSystem, isFalse);
      expect(update.note, 'The ordinary Windows updates waiting go in first.');
      expect(update.installing, isFalse);
      expect(pendingUpdateFromJson({'name': 'Firefox', 'kind': 'Application'}).isFeatureUpgrade, isFalse);
      expect(update.retryPausedSince, isNull);
      expect(
        pendingUpdateFromJson({..._featureUpgrade, 'retryPausedSince': '2026-12-10T01:00:00+00:00'}).retryPausedSince?.toUtc(),
        DateTime.utc(2026, 12, 10, 1),
      );
    });

    test('says what happened in words, with the count and the versions', () {
      final data = hostActivityFromJson(_json());

      expect(data.events[0].summary, 'Failed to install Windows (2 tries)');
      expect(data.events[1].summary, 'Patch now requested for Windows');
      expect(data.events[2].summary, 'Patched Firefox 131.0 → 132.0');
    });

    test('reads the error codes and updates out of the agent output, each once', () {
      const text = 'install result code 4, 0x800F081F: 2026-12 Security Update (KB5143579)\n'
          'install result code 4, 0x80240035: .NET (kb5137282); KB5143579 again 0x800f081f';

      expect(osFailureCodes(text), ['0x800F081F', '0x80240035']);
      expect(osFailureKbs(text), ['KB5143579', 'KB5137282']);
      expect(osFailureCodes('no codes here'), isEmpty);
    });

    test('an unknown kind degrades rather than throwing', () {
      expect(hostEventKindFromJson('SomethingNew'), HostEventKind.patchFailed);
    });
  });

  group('the screen', () {
    late _Activity activity;
    late _Applications applications;

    setUp(() {
      activity = _Activity(_json());
      applications = _Applications();
    });
    tearDown(() => locator.reset());

    Future<void> pump(WidgetTester tester) async {
      locator
        ..registerSingleton(GetHostActivity(activity))
        ..registerSingleton(SetHostActivityRetention(activity))
        ..registerSingleton(RequestForcedPatchRuns(applications));

      tester.view.physicalSize = const Size(1500, 1400);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.reset);

      await tester.pumpWidget(
        MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: HostActivityScreen(hostId: 'h1'))),
      );
      await tester.pumpAndSettle();
    }

    testWidgets('the overview says why it is failing and counts what is open', (tester) async {
      await pump(tester);

      expect(find.text('Activity on BNN-ZO2'), findsOneWidget);
      expect(find.textContaining('last user alice.smith'), findsOneWidget);
      expect(find.text('WINDOWS UPDATE ERROR 0X80070643'), findsOneWidget);
      expect(find.textContaining('could not finish installing'), findsOneWidget);
      expect(find.text('Suggested fix: Restart the Windows Update service.'), findsOneWidget);
    });

    testWidgets('the Activity tab lists the events, and a Patch now line names who pressed it', (tester) async {
      await pump(tester);

      await tester.tap(find.text('ACTIVITY'));
      await tester.pumpAndSettle();

      expect(find.text('Patch now requested for Windows'), findsOneWidget);
      expect(find.text('by david@example.com'), findsOneWidget);
      expect(find.text('Patched Firefox 131.0 → 132.0'), findsOneWidget);
      expect(find.text('Kept for 6 months.'), findsOneWidget);
    });

    testWidgets('a Patched Windows line opens to the updates installed, read from the Update history', (tester) async {
      activity.json = {
        ...activity.json,
        'events': [
          {'id': 'p1', 'occurredUtc': '2026-11-05T02:00:00Z', 'kind': 'OperatingSystemPatched', 'subject': 'Windows', 'count': 1},
        ],
      };
      locator.registerSingleton(GetUpdateHistory(_History(updateHistoryFromJson({
        'hostId': 'h1',
        'hostname': 'BNN-ZO2',
        'entries': [
          {'occurredUtc': '2026-11-05T01:50:00Z', 'title': '2026-11 Cumulative Update (KB5044321)', 'operation': 'Install', 'result': 'Succeeded'},
        ],
      }))));
      await pump(tester);
      await tester.tap(find.text('ACTIVITY'));
      await tester.pumpAndSettle();
      expect(find.textContaining('KB5044321'), findsNothing);

      await tester.tap(find.text('Patched Windows'));
      await tester.pumpAndSettle();

      expect(find.textContaining('2026-11 Cumulative Update (KB5044321)'), findsOneWidget);
    });

    testWidgets('a filter leaves only its kind', (tester) async {
      await pump(tester);
      await tester.tap(find.text('ACTIVITY'));
      await tester.pumpAndSettle();

      await tester.tap(find.text('FAILURES'));
      await tester.pumpAndSettle();

      expect(find.text('Failed to install Windows (2 tries)'), findsOneWidget);
      expect(find.text('Patch now requested for Windows'), findsNothing);
    });

    testWidgets('a failure line opens to the install output', (tester) async {
      await pump(tester);
      await tester.tap(find.text('ACTIVITY'));
      await tester.pumpAndSettle();
      expect(find.textContaining('KB5044321'), findsNothing);

      await tester.tap(find.text('Failed to install Windows (2 tries)'));
      await tester.pumpAndSettle();

      // The raw output, and the same update named in the card's own row.
      expect(find.text('ERROR 0x80070643 installing KB5044321'), findsOneWidget);
      expect(find.byKey(const Key('os-failure-card')), findsOneWidget);
    });

    testWidgets('a failed Windows update opens a card: cause, what to do, codes, updates and where Windows keeps its own list',
        (tester) async {
      await pump(tester);
      await tester.tap(find.text('ACTIVITY'));
      await tester.pumpAndSettle();
      expect(find.text('Click for details'), findsOneWidget);

      await tester.tap(find.text('Failed to install Windows (2 tries)'));
      await tester.pumpAndSettle();

      expect(find.text('Click for details'), findsNothing);
      expect(find.text('Windows Update error 0x80070643'), findsOneWidget);
      expect(find.text('What to do: Restart the Windows Update service.'), findsOneWidget);
      expect(find.text('KB5044321'), findsOneWidget);
      expect(find.text('0x80070643'), findsOneWidget);
      expect(find.text('Windows 11 Pro 26H2 (26300)'), findsWidgets);
      expect(find.textContaining(windowsHistoryPath), findsOneWidget);
    });

    testWidgets('an application that failed gets the plain output and no card', (tester) async {
      activity.json = _json(events: [
        {
          'id': 'a1',
          'occurredUtc': '2026-11-05T02:00:00Z',
          'kind': 'PatchFailed',
          'subject': 'Firefox',
          'detail': 'exit 1',
          'count': 1,
        },
      ], failures: []);
      await pump(tester);
      await tester.tap(find.text('ACTIVITY'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('Failed to install Firefox'));
      await tester.pumpAndSettle();

      expect(find.text('exit 1'), findsOneWidget);
      expect(find.byKey(const Key('os-failure-card')), findsNothing);
    });

    testWidgets('Pending updates marks the failed one', (tester) async {
      await pump(tester);

      await tester.tap(find.text('PENDING UPDATES'));
      await tester.pumpAndSettle();

      expect(find.text('FAILED'), findsOneWidget);
      expect(find.text('WAITING'), findsOneWidget);
    });

    testWidgets('Logs shows the output of the failed try', (tester) async {
      await pump(tester);

      await tester.tap(find.text('LOGS'));
      await tester.pumpAndSettle();

      expect(find.textContaining('KB5044321'), findsOneWidget);
      expect(find.text('Copy'), findsOneWidget);
    });

    testWidgets('Patch now asks to confirm and then sends one instruction for this host', (tester) async {
      await pump(tester);

      await tester.tap(find.text('Patch now'));
      await tester.pumpAndSettle();
      expect(applications.sent, isEmpty, reason: 'nothing is sent until it is confirmed');

      await tester.tap(find.text('Patch now').last);
      await tester.pumpAndSettle();

      expect(applications.sent, [
        ['BNN-ZO2'],
      ]);
      expect(find.textContaining('Patch now sent'), findsOneWidget);
    });

    testWidgets('a host that needs a restart says so, with when and why', (tester) async {
      activity = _Activity(_json(os: 'Ubuntu 24.04', pending: [], failures: [], restartSince: '2026-11-05T10:00:00Z'));
      await pump(tester);

      expect(find.text('RESTART NEEDED'), findsOneWidget);
      expect(find.textContaining('linux-image-6.8.0-52-generic'), findsOneWidget);
    });

    testWidgets('a host that needs no restart shows no restart card', (tester) async {
      await pump(tester);

      expect(find.text('RESTART NEEDED'), findsNothing);
    });

    testWidgets('a host that is not Windows has no Patch now', (tester) async {
      activity = _Activity(_json(os: 'macOS 15.2'));
      await pump(tester);

      expect(find.text('Patch now'), findsNothing);
    });

    testWidgets('Pending updates shows the feature upgrade and why it waits', (tester) async {
      activity = _Activity(_json(os: 'Windows 11 Pro 25H2 (26200)', pending: [_featureUpgrade], failures: []));
      await pump(tester);

      await tester.tap(find.text('PENDING UPDATES'));
      await tester.pumpAndSettle();

      expect(find.text('Feature upgrade'), findsOneWidget);
      expect(find.text('Windows 11, version 26H2'), findsOneWidget);
      expect(find.text('The ordinary Windows updates waiting go in first.'), findsOneWidget);
      expect(find.text('WAITING'), findsOneWidget);
    });

    testWidgets('a feature upgrade installing says so', (tester) async {
      activity = _Activity(_json(pending: [
        {..._featureUpgrade, 'note': 'Installing now. A restart finishes it.', 'installing': true},
      ], failures: []));
      await pump(tester);

      await tester.tap(find.text('PENDING UPDATES'));
      await tester.pumpAndSettle();

      expect(find.text('INSTALLING'), findsOneWidget);
      expect(find.text('WAITING'), findsNothing);
    });

    testWidgets('a feature upgrade alone offers no Patch now, which does not install one', (tester) async {
      activity = _Activity(_json(pending: [_featureUpgrade], failures: []));
      await pump(tester);

      expect(find.text('Patch now'), findsNothing);
    });

    /// IP-1177: the agent waits three days after a failed feature upgrade, and Patch now lifts the wait.
    testWidgets('a feature upgrade waiting after a failed try offers Patch now, which lifts the wait', (tester) async {
      activity = _Activity(_json(pending: [
        {
          ..._featureUpgrade,
          'note': 'The last try failed less than three days ago, and the failure is on Failed Updates. '
              'Patch now lifts the three-day wait and tries it again straight away.',
          'retryPausedSince': '2026-12-10T01:00:00+00:00',
        },
      ], failures: []));
      await pump(tester);

      await tester.tap(find.text('Patch now'));
      await tester.pumpAndSettle();
      expect(find.text('Feature upgrade retry wait'), findsOneWidget);
      await tester.tap(find.text('Patch now').last);
      await tester.pumpAndSettle();

      expect(applications.sent, [
        ['BNN-ZO2'],
      ]);
    });

    testWidgets('a Windows host with nothing waiting or failed has no Patch now', (tester) async {
      activity = _Activity(_json(pending: [], failures: []));
      await pump(tester);

      expect(find.text('Patch now'), findsNothing);
      expect(find.text('NO OPEN FAILURES'), findsOneWidget);
    });

    testWidgets('changing the retention sends the chosen months and shows them', (tester) async {
      await pump(tester);
      await tester.tap(find.text('ACTIVITY'));
      await tester.pumpAndSettle();

      await tester.tap(find.text('Change'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('6 months').last);
      await tester.pumpAndSettle();
      await tester.tap(find.text('12 months').last);
      await tester.pumpAndSettle();
      await tester.tap(find.text('Save'));
      await tester.pumpAndSettle();

      expect(activity.retentionSet, [12]);
      expect(find.text('Kept for 12 months.'), findsOneWidget);
    });
  });
}
