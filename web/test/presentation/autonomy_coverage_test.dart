import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/platform/page_navigator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/domain/entities/fleet_coverage.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/autonomy_usecases.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_coverage.dart';

/// The Autonomy page's Coverage panel (IP-1320). Placeholders only.
class _Repo extends Fake implements AutonomyRepository {
  _Repo(this.coverageAnswer);

  FleetCoverage coverageAnswer;
  Object? failure;
  int reads = 0;

  @override
  Future<FleetCoverage> coverage() async {
    reads++;
    if (failure != null) throw failure!;
    return coverageAnswer;
  }
}

class _Navigator extends Fake implements PageNavigator {
  final opened = <String>[];

  @override
  void openInNewTab(String url) => opened.add(url);
}

FleetCoverage _full() => fleetCoverageFromJson({
      'crowdStrikeAvailable': true,
      'crowdStrikePulledUtc': '2026-12-22T01:00:00+00:00',
      'snipePulledUtc': '2026-12-22T02:00:00+00:00',
      'inCrowdStrikeNotKintsugi': {
        'count': 2,
        'truncated': false,
        'items': [
          {'hostname': 'ghost-1', 'serial': 'GHOST0001', 'platform': 'Windows', 'productType': 'Server', 'lastSeenUtc': '2026-12-21T00:00:00+00:00', 'agentVersion': '7.18'},
          {'hostname': 'ghost-2', 'serial': 'GHOST0002', 'platform': 'Windows', 'productType': 'Workstation'},
        ],
      },
      'inKintsugiNotCrowdStrike': {
        'count': 1,
        'truncated': false,
        'items': [
          {'hostId': 'h1', 'hostname': 'PC-0001', 'serial': 'SERIAL0001', 'platform': 'Windows', 'word': 'notInCrowdStrike'},
        ],
      },
      'notInSnipe': {'count': 0, 'truncated': false, 'items': []},
      'retiredButOnline': {
        'count': 1,
        'truncated': false,
        'items': [
          {'hostId': 'h2', 'hostname': 'PC-0002', 'serial': 'SERIAL0002', 'snipeStatus': 'Retired', 'assetTag': 'TAG-2', 'link': 'https://snipe.example.com/hardware/2'},
        ],
      },
      'onlineInCrowdStrikeSilentInKintsugi': {
        'count': 1,
        'truncated': false,
        'items': [
          {'hostId': 'h4', 'hostname': 'PC-0004', 'serial': 'SERIAL0004', 'platform': 'Windows', 'word': 'deadAgent', 'reason': "Seen by CrowdStrike 20 minutes ago, last checked in to Kintsugi 3 days ago: the agent isn't reaching the server."},
        ],
      },
      'deployedNotInKintsugi': {
        'count': 1,
        'truncated': false,
        'items': [
          {'assetTag': 'TAG-3', 'serial': 'GHOST0003', 'model': 'Model 3', 'status': 'Ready to Deploy', 'link': 'https://snipe.example.com/hardware/3'},
        ],
      },
    });

void main() {
  final navigator = _Navigator();
  String? location;

  tearDown(() => locator.reset());

  Future<void> pump(WidgetTester tester, _Repo repo) async {
    locator
      ..registerSingleton(GetFleetCoverage(repo))
      ..registerSingleton<PageNavigator>(navigator);
    tester.view.physicalSize = const Size(1500, 1200);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    location = null;
    final router = GoRouter(routes: [
      GoRoute(path: '/', builder: (_, _) => const Scaffold(body: SingleChildScrollView(child: CoveragePanel()))),
      GoRoute(
        path: '/hosts',
        builder: (_, s) {
          location = s.uri.toString();
          return const Scaffold(body: Text('HOSTS'));
        },
      ),
    ]);
    await tester.pumpWidget(MaterialApp.router(theme: AppTheme.light(), routerConfig: router));
    await tester.pump();
    await tester.pump();
  }

  testWidgets('shows six tiles, each with its number', (tester) async {
    await pump(tester, _Repo(_full()));

    for (var i = 0; i < 6; i++) {
      expect(find.byKey(Key('coverage-tile-$i')), findsOneWidget);
    }
    expect(find.text('ONLINE IN CROWDSTRIKE, SILENT IN KINTSUGI'), findsOneWidget);
    expect(find.text('IN CROWDSTRIKE, NOT IN KINTSUGI'), findsOneWidget);
    expect(find.text('IN KINTSUGI, NOT IN CROWDSTRIKE'), findsOneWidget);
    expect(find.text('NOT IN SNIPE-IT'), findsOneWidget);
    expect(find.text('RETIRED BUT STILL ONLINE'), findsOneWidget);
    expect(find.text('DEPLOYED IN SNIPE-IT, NOT IN KINTSUGI'), findsOneWidget);
    expect(find.text('2'), findsOneWidget);
    expect(find.textContaining('last 14 days'), findsOneWidget);
    expect(find.textContaining('as of'), findsWidgets);
  });

  testWidgets('with no CrowdStrike view or Snipe-IT read, a tile shows a dash and the hint, and does not open', (tester) async {
    await pump(tester, _Repo(const FleetCoverage(crowdStrikeAvailable: false)));

    expect(find.text('—'), findsNWidgets(6));
    expect(find.text('CrowdStrike device list not read yet: Settings > CrowdStrike'), findsNWidgets(3));
    expect(find.text('Snipe-IT not read yet: Settings > Snipe-IT'), findsNWidgets(3));
    await tester.tap(find.byKey(const Key('coverage-tile-0')));
    await tester.pump();
    expect(find.byKey(const Key('coverage-list-0')), findsNothing);
  });

  testWidgets('a tile opens its list, one at a time, and a second press closes it', (tester) async {
    await pump(tester, _Repo(_full()));

    await tester.tap(find.byKey(const Key('coverage-tile-0')));
    await tester.pump();
    expect(find.byKey(const Key('coverage-list-0')), findsOneWidget);
    expect(find.text('ghost-1'), findsOneWidget);
    expect(find.text('Showing 2 of 2.'), findsOneWidget);

    await tester.tap(find.byKey(const Key('coverage-tile-1')));
    await tester.pump();
    expect(find.byKey(const Key('coverage-list-0')), findsNothing);
    expect(find.byKey(const Key('coverage-list-1')), findsOneWidget);
    expect(find.text('Not in CrowdStrike'), findsOneWidget);

    await tester.tap(find.byKey(const Key('coverage-tile-1')));
    await tester.pump();
    expect(find.byKey(const Key('coverage-list-1')), findsNothing);
  });

  testWidgets('a Kintsugi host row links to the Hosts page searched by its serial', (tester) async {
    await pump(tester, _Repo(_full()));

    await tester.tap(find.byKey(const Key('coverage-tile-1')));
    await tester.pump();
    await tester.tap(find.text('Open'));
    await tester.pumpAndSettle();

    expect(location, '/hosts?search=SERIAL0001');
  });

  testWidgets('a Snipe-IT row opens its asset in a new tab', (tester) async {
    await pump(tester, _Repo(_full()));

    await tester.tap(find.byKey(const Key('coverage-tile-4')));
    await tester.pump();
    await tester.tap(find.text('Open in Snipe-IT'));

    expect(navigator.opened.last, 'https://snipe.example.com/hardware/3');
  });

  testWidgets('a list the server cut says so', (tester) async {
    final cut = fleetCoverageFromJson({
      'crowdStrikeAvailable': true,
      'inCrowdStrikeNotKintsugi': {
        'count': 1500,
        'truncated': true,
        'items': [
          {'hostname': 'ghost-1', 'serial': 'GHOST0001'},
        ],
      },
    });
    await pump(tester, _Repo(cut));

    await tester.tap(find.byKey(const Key('coverage-tile-0')));
    await tester.pump();
    expect(find.text('1,500'), findsOneWidget);
    expect(find.text('Showing the first 1 of 1500.'), findsOneWidget);
  });

  testWidgets('a failed read says so in the panel and nothing else on the page is lost', (tester) async {
    final repo = _Repo(_full())..failure = const ApiException('boom');
    await pump(tester, repo);

    expect(find.text('boom'), findsOneWidget);
    expect(find.byKey(const Key('coverage-tile-0')), findsNothing);
  });

  testWidgets('the sixth tile opens the hosts whose agent is silent, with the reason', (tester) async {
    await pump(tester, _Repo(_full()));

    await tester.tap(find.byKey(const Key('coverage-tile-5')));
    await tester.pump();

    expect(find.byKey(const Key('coverage-list-5')), findsOneWidget);
    expect(find.text('PC-0004'), findsOneWidget);
    expect(find.textContaining("the agent isn't reaching the server"), findsOneWidget);
  });
}
