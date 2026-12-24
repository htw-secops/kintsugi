import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/platform/file_picker.dart';
import 'package:kintsugi_web/core/platform/page_navigator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/widgets/status_chip.dart';
import 'package:kintsugi_web/data/models/host_mapper.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/host_usecases.dart';
import 'package:kintsugi_web/presentation/hosts/hosts_screen.dart';

/// The Hosts table's CrowdStrike and Snipe-IT columns (IP-1320). Placeholders only.
class _Repo extends Fake implements HostRepository {
  _Repo(this.hosts);

  final List<HostSummary> hosts;

  @override
  Future<List<HostSummary>> list() async => hosts;
}

class _Picker extends Fake implements FilePicker {}

class _Navigator extends Fake implements PageNavigator {
  final opened = <String>[];

  @override
  void openInNewTab(String url) => opened.add(url);
}

Map<String, dynamic> _host(String id, String name, {String? word, String? reason, Map<String, dynamic>? snipe, String? agents}) => {
      'id': id,
      'hostname': name,
      'serialNumber': 'S-$name',
      'status': 1,
      'lastSeenUtc': DateTime.now().toUtc().toIso8601String(),
      'securityAgents': agents,
      'crowdStrike': word,
      'crowdStrikeReason': reason,
      'snipe': snipe,
    };

void main() {
  final navigator = _Navigator();

  tearDown(() => locator.reset());

  Future<void> pump(WidgetTester tester, List<Map<String, dynamic>> hosts) async {
    final repo = _Repo([for (final h in hosts) hostFromJson(h)]);
    locator
      ..registerSingleton(GetHosts(repo))
      ..registerSingleton(RequestHostRemoval(repo))
      ..registerSingleton(UpdateHostProfiles(repo))
      ..registerSingleton(RevealAssignedPerson(repo))
      ..registerSingleton(ClearAssignedPerson(repo))
      ..registerSingleton(SetHostMaintenance(repo))
      ..registerSingleton(ImportHostProfiles(repo))
      ..registerSingleton<FilePicker>(_Picker())
      ..registerSingleton<PageNavigator>(navigator);
    tester.view.physicalSize = const Size(1750, 1400);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    final router = GoRouter(routes: [GoRoute(path: '/', builder: (_, _) => const Scaffold(body: HostsScreen()))]);
    await tester.pumpWidget(MaterialApp.router(theme: AppTheme.light(), routerConfig: router));
    await tester.pump();
    await tester.pump();
    addTearDown(() => tester.pumpWidget(const SizedBox()));
  }

  testWidgets('the column is headed CrowdStrike, with a chip for the word and both views in its tooltip', (tester) async {
    await pump(tester, [
      _host('1', 'alpha', word: 'ok', reason: 'On the device: running (7.18). In CrowdStrike: last seen 2 hours ago, normal.', agents: 'OK'),
      _host('2', 'bravo', word: 'notInCrowdStrike', agents: 'OK'),
      _host('3', 'charlie', word: 'notSeen', agents: 'OK'),
      _host('4', 'delta', word: 'contained', agents: 'OK'),
    ]);

    expect(find.text('CROWDSTRIKE'), findsOneWidget);
    expect(find.text('SECURITY AGENTS'), findsNothing);
    expect(find.text('SNIPE-IT'), findsOneWidget);

    StatusChip chip(String label) => tester.widget<StatusChip>(find.widgetWithText(StatusChip, label.toUpperCase()));
    expect(chip('OK').statusKey, 'up-to-date');
    expect(chip('Not in CrowdStrike').statusKey, 'patch-failed');
    expect(chip('Contained').statusKey, 'patch-failed');
    expect(chip('Not seen 7+ days').statusKey, 'update-available');
    final tip = tester.widget<Tooltip>(find.ancestor(of: find.widgetWithText(StatusChip, 'OK'), matching: find.byType(Tooltip)).first);
    expect(tip.message, contains('last seen 2 hours ago'));
  });

  testWidgets('a host from an older server, with no word, still shows the device view it always did', (tester) async {
    await pump(tester, [_host('1', 'alpha', agents: 'STOPPED')]);
    expect(find.text('STOPPED'), findsOneWidget);
  });

  testWidgets('the Snipe-IT chips: status coloured by type, Not in Snipe-IT red, Duplicate amber, a dash for an unmatchable serial', (tester) async {
    await pump(tester, [
      _host('1', 'alpha', snipe: {'state': 'matched', 'statusName': 'Ready to Deploy', 'statusType': 'deployable', 'assetTag': 'TAG-1', 'modelName': 'Model 1', 'checkedOut': true}),
      _host('2', 'bravo', snipe: {'state': 'matched', 'statusName': 'Pending Wipe', 'statusType': 'pending'}),
      _host('3', 'charlie', snipe: {'state': 'matched', 'statusName': 'Retired', 'statusType': 'undeployable'}),
      _host('4', 'delta', snipe: {'state': 'notInSnipe'}),
      _host('5', 'echo', snipe: {'state': 'duplicate'}),
      _host('6', 'foxtrot', snipe: {'state': 'unmatchableSerial'}),
      _host('7', 'golf'),
    ]);

    StatusChip chip(String label) => tester.widget<StatusChip>(find.widgetWithText(StatusChip, label.toUpperCase()));
    expect(chip('Ready to Deploy').statusKey, 'up-to-date');
    expect(chip('Pending Wipe').statusKey, 'update-available');
    expect(chip('Retired').statusKey, 'patch-failed');
    expect(chip('Not in Snipe-IT').statusKey, 'patch-failed');
    expect(chip('Duplicate').statusKey, 'update-available');
    // The unmatchable serial's cell is a dash with the reason as its tooltip; golf (no snapshot yet) has an empty cell.
    expect(find.byKey(const Key('snipe-6')), findsOneWidget);
    expect(find.descendant(of: find.byKey(const Key('snipe-6')), matching: find.text('—')), findsOneWidget);
    expect(find.descendant(of: find.byKey(const Key('snipe-7')), matching: find.byType(StatusChip)), findsNothing);
    final tip = tester.widget<Tooltip>(find.ancestor(of: find.widgetWithText(StatusChip, 'READY TO DEPLOY'), matching: find.byType(Tooltip)).first);
    expect(tip.message, allOf(contains('Asset tag TAG-1'), contains('Model 1'), contains('checked out')));
  });

  testWidgets('a chip with a link opens the asset in a new tab', (tester) async {
    await pump(tester, [
      _host('1', 'alpha', snipe: {'state': 'matched', 'statusName': 'Ready to Deploy', 'statusType': 'deployable', 'link': 'https://snipe.example.com/hardware/1'}),
    ]);

    await tester.tap(find.byKey(const Key('snipe-link-1')));
    expect(navigator.opened, ['https://snipe.example.com/hardware/1']);
  });
}
