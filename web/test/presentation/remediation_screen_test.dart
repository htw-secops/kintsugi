import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/platform/page_navigator.dart';
import 'package:kintsugi_web/core/router/app_router.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/remediation.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/remediation_usecases.dart';
import 'package:kintsugi_web/presentation/remediation/remediation_screen.dart';

RemediationTask _t(String key, String group, String kind, String title,
        {String status = 'open', String fixKind = 'patch', String needs = 'person', bool closedByCheck = false}) =>
    RemediationTask(
        key: key, group: group, kind: kind, title: title, why: 'Why $title', affects: '4 devices', fix: 'Patch now', fixKind: fixKind, status: status,
        needs: needs, closedByCheck: closedByCheck);

class _Repo implements RemediationRepository {
  _Repo(this.tasks);

  List<RemediationTask> tasks;
  DateTime? devicesValidUntilUtc;
  DateTime? lastCheckedUtc;
  final calls = <String>[];

  @override
  Future<RemediationBoard> read() async =>
      (tasks: tasks, devicesValidUntilUtc: devicesValidUntilUtc, lastCheckedUtc: lastCheckedUtc, nextCheckUtc: lastCheckedUtc?.add(const Duration(hours: 3)));

  @override
  Future<RemediationBoard> check() async {
    calls.add('check');
    lastCheckedUtc = DateTime.utc(2026, 12, 21, 4, 0);
    return read();
  }

  @override
  Future<void> setStatus(RemediationTask task, String action) async {
    calls.add('$action ${task.key}');
    tasks = [
      for (final t in tasks)
        if (t.key == task.key)
          RemediationTask(
            key: t.key, group: action == 'done' ? 'done' : t.group, kind: t.kind, title: t.title, why: t.why, affects: t.affects, fix: t.fix,
            fixKind: t.fixKind, status: action == 'done' ? 'done' : 'inProgress', owner: 'Roman')
        else
          t,
    ];
  }
}

class _Nav implements PageNavigator {
  final opened = <String>[];

  @override
  void openAppRouteInNewTab(String route) => opened.add(route);

  @override
  dynamic noSuchMethod(Invocation invocation) => null;
}

void main() {
  late _Repo repo;
  late _Nav nav;

  setUp(() {
    repo = _Repo([
      _t('app:chrome', 'now', 'kev', 'Update Chrome'),
      _t('app:zoom', 'next', 'cve', 'Update Zoom'),
      _t('scripts:unsigned', 'next', 'script', 'Review and sign 2 scripts', fixKind: 'sign'),
      _t('cause:disconnected', 'blocked', 'patching', 'Wait for 42 devices', status: 'blocked', fixKind: 'queue'),
    ]);
    nav = _Nav();
    locator
      ..registerSingleton(GetRemediation(repo))
      ..registerSingleton(SetRemediationStatus(repo))
      ..registerSingleton(RunRemediationCheck(repo))
      ..registerSingleton<PageNavigator>(nav);
  });
  tearDown(() => locator.reset());

  Future<void> pump(WidgetTester tester) async {
    tester.view.physicalSize = const Size(1600, 1400);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: RemediationScreen())));
    await tester.pumpAndSettle();
  }

  testWidgets('groups the tasks under Now, Next and Blocked, worst first', (tester) async {
    await pump(tester);
    expect(find.text('Now'), findsOneWidget);
    expect(find.text('Next'), findsOneWidget);
    expect(find.text('Blocked'), findsWidgets);
    expect(find.text('Update Chrome'), findsOneWidget);
    expect(find.text('Review and sign 2 scripts'), findsOneWidget);
  });

  testWidgets('an expired device count disappears without hiding unrelated tasks', (tester) async {
    repo.tasks.add(_t('devices:kev', 'now', 'kev', 'Fix exploited CVEs on 3 devices'));
    repo.devicesValidUntilUtc = DateTime.now().toUtc().add(const Duration(seconds: 10));
    await pump(tester);
    expect(find.text('Fix exploited CVEs on 3 devices'), findsOneWidget);
    await tester.pump(const Duration(seconds: 11));
    expect(find.text('Fix exploited CVEs on 3 devices'), findsNothing);
    expect(find.textContaining('KEV device count unavailable'), findsOneWidget);
    expect(find.text('Update Chrome'), findsOneWidget);
    await tester.pumpWidget(const SizedBox());
  });

  testWidgets('a view shows only its kind of task', (tester) async {
    await pump(tester);
    await tester.tap(find.text('Exploited (KEV)'));
    await tester.pumpAndSettle();
    expect(find.text('Update Chrome'), findsOneWidget);
    expect(find.text('Update Zoom'), findsNothing);
  });

  testWidgets('Start records it and opens where the fix is, in a new tab', (tester) async {
    await pump(tester);
    await tester.tap(find.byKey(const Key('start-scripts:unsigned')));
    await tester.pumpAndSettle();
    expect(repo.calls, ['start scripts:unsigned']);
    expect(nav.opened, [Routes.upgradeScripts]);
    expect(find.text('In progress · Roman'), findsOneWidget);
    expect(find.descendant(of: find.byKey(const Key('start-scripts:unsigned')), matching: find.text('Open')), findsOneWidget);
  });

  testWidgets('ticking Done moves a task to Done today', (tester) async {
    await pump(tester);
    await tester.tap(find.byKey(const Key('done-app:zoom')));
    await tester.pumpAndSettle();
    expect(repo.calls, ['done app:zoom']);
    expect(find.text('Update Zoom'), findsNothing);   // gone from All
    await tester.tap(find.text('Done today'));
    await tester.pumpAndSettle();
    expect(find.text('Update Zoom'), findsOneWidget);
    expect(find.text('Done by Roman'), findsOneWidget);
  });

  testWidgets('the title opens the same place as Start, without recording anything', (tester) async {
    await pump(tester);
    await tester.tap(find.byKey(const Key('open-scripts:unsigned')));
    await tester.pumpAndSettle();
    expect(nav.opened, [Routes.upgradeScripts]);
    expect(repo.calls, isEmpty);
  });

  test('an application task opens on that application, and the lists open on their tab', () {
    expect(remediationFixRoute('patch', target: 'Google Chrome'), '/applications?search=Google+Chrome');
    expect(remediationFixRoute('research', target: 'Zoom'), '/applications?search=Zoom');
    expect(remediationFixRoute('patch'), Routes.applications);
    expect(remediationFixRoute('vendor', target: 'Office'), '/vulnerabilities?view=applications');
    expect(remediationFixRoute('devices'), '/vulnerabilities?view=devices');
  });

  test('each fix kind has a screen', () {
    expect(remediationFixRoute('sign'), Routes.upgradeScripts);
    expect(remediationFixRoute('repair'), Routes.applicationsFailed);
    expect(remediationFixRoute('mapping'), contains('status=suggested'));
  });

  testWidgets('each task says who has to act, and the summary counts them', (tester) async {
    repo.tasks = [
      _t('app:chrome', 'now', 'kev', 'Update Chrome', status: 'waiting', needs: 'automatic'),
      _t('app:zoom', 'next', 'cve', 'Update Zoom'),
      _t('app:7zip', 'next', 'cve', 'Update 7-Zip'),
      _t('app:old', 'done', 'cve', 'Update Old', status: 'done', needs: 'done', closedByCheck: true),
    ];
    repo.lastCheckedUtc = DateTime.utc(2026, 12, 21, 4, 0);
    await pump(tester);

    expect(find.text('Needs a person'), findsWidgets);
    expect(find.textContaining('2 need a person'), findsOneWidget);
    expect(find.textContaining('1 clear by themselves'), findsOneWidget);
    expect(find.textContaining('1 closed automatically today'), findsOneWidget);
    expect(find.text('Fix approved, waiting for devices'), findsOneWidget);

    await tester.tap(find.text('Automatic').first);
    await tester.pumpAndSettle();
    expect(find.text('Update Chrome'), findsOneWidget);
    expect(find.text('Update Zoom'), findsNothing);

    await tester.tap(find.text('Done today'));
    await tester.pumpAndSettle();
    expect(find.text('DONE AUTOMATICALLY'), findsOneWidget);
    expect(find.text('The check found the problem gone'), findsOneWidget);
  });

  testWidgets('Check now runs the server check and shows when it ran', (tester) async {
    await pump(tester);
    expect(find.textContaining('Not checked yet'), findsOneWidget);

    await tester.tap(find.byKey(const Key('check-now')));
    await tester.pumpAndSettle();

    expect(repo.calls, contains('check'));
    expect(find.textContaining('Last checked'), findsOneWidget);
    expect(find.textContaining('next check about'), findsOneWidget);
  });
}
