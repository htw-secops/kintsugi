import 'package:bloc_test/bloc_test.dart';
import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/domain/entities/snipe_it.dart';
import 'package:kintsugi_web/domain/repositories/snipe_it_repository.dart';
import 'package:kintsugi_web/domain/usecases/snipe_it_usecases.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/presentation/settings/snipe_it_bloc.dart';
import 'package:kintsugi_web/presentation/settings/snipe_it_screen.dart';

SnipeItSettings _settings({bool allowNextRun = false, SnipeItRunReport? lastRun}) => SnipeItSettings(
      url: 'https://snipe.example.com',
      hasToken: true,
      isConnected: true,
      enabled: true,
      dryRun: true,
      allowNextRun: allowNextRun,
      laptopCategoryId: null,
      desktopCategoryId: null,
      tabletCategoryId: null,
      fieldsetId: null,
      fieldMap: const {},
      tabletPatterns: const ['Surface Pro'],
      facts: const [SnipeItFact('ram', 'RAM')],
      lastRunUtc: null,
      lastRun: lastRun,
    );

const _report = SnipeItRunReport(
  atUtc: null,
  dryRun: true,
  succeeded: true,
  error: null,
  hosts: 1,
  matched: 1,
  notInSnipe: 0,
  updated: 1,
  unchanged: 0,
  failed: 0,
  breaker: null,
  skipped: [],
  failures: [],
  warnings: [],
  plan: [],
  planTruncated: false,
);

class _FakeRepository implements SnipeItSettingsRepository {
  SnipeItSettings stored = _settings();
  SnipeItSyncStatus status = const SnipeItSyncStatus(running: false);
  Object? syncFailure;
  Object? optionsFailure;
  SnipeItSettingsUpdate? saved;
  int reads = 0;

  @override
  Future<SnipeItSettings> read() async {
    reads++;
    return stored;
  }

  @override
  Future<SnipeItSettings> update(SnipeItSettingsUpdate update) async {
    saved = update;
    return stored;
  }

  @override
  Future<SnipeItOptions> options() async {
    if (optionsFailure != null) throw optionsFailure!;
    return const SnipeItOptions(
      fields: [SnipeItCustomField(901, 'Memory', '_snipeit_memory_901')],
      statusLabels: [SnipeItChoice(2, 'Deployed')],
      categories: [],
      fieldsets: [],
    );
  }

  @override
  Future<SnipeItSettings> allowNextRun() async => stored = _settings(allowNextRun: true);

  @override
  Future<SnipeItSyncStatus> startSync() async {
    if (syncFailure != null) throw syncFailure!;
    return status = const SnipeItSyncStatus(running: true);
  }

  @override
  Future<SnipeItSyncStatus> syncStatus() async => status;

  String? pasted;

  @override
  Future<SnipeItOfficeNetworkPaste> parseOfficeNetworks(String text) async {
    pasted = text;
    return const SnipeItOfficeNetworkPaste(
      [SnipeItOfficeNetwork('192.0.2.0/24', 71, 'Office A')],
      [SnipeItRefusedLine(2, '10.1 = 5', 'not an IPv4 network')],
    );
  }
}

SnipeItBloc _bloc(_FakeRepository r) => SnipeItBloc(
      getSettings: GetSnipeItSettings(r),
      updateSettings: UpdateSnipeItSettings(r),
      getOptions: GetSnipeItOptions(r),
      allowNextRun: AllowNextSnipeItRun(r),
      startSync: StartSnipeItSync(r),
      getSyncStatus: GetSnipeItSyncStatus(r),
      parseOfficeNetworks: ParseSnipeItOfficeNetworks(r),
    );

void main() {
  late _FakeRepository repository;
  setUp(() => repository = _FakeRepository());

  blocTest<SnipeItBloc, SnipeItState>(
    'loads the settings and the sync status',
    build: () => _bloc(repository),
    act: (bloc) => bloc.add(const SnipeItRequested()),
    verify: (bloc) {
      expect(bloc.state.settings.value, _settings());
      expect(bloc.state.settings.loading, isFalse);
      expect(bloc.isPolling, isFalse);
    },
  );

  blocTest<SnipeItBloc, SnipeItState>(
    'Sync Now starts a run and follows it; when it ends the settings are read again for the report',
    build: () => _bloc(repository),
    act: (bloc) async {
      bloc.add(const SnipeItRequested());
      await Future<void>.delayed(Duration.zero);
      bloc.add(const SnipeItSyncRequested());
      await Future<void>.delayed(Duration.zero);
      expect(bloc.isPolling, isTrue);
      repository
        ..status = const SnipeItSyncStatus(running: false, message: 'Dry run finished.')
        ..stored = _settings(lastRun: _report);
      bloc.add(const SnipeItSyncStatusRequested());
    },
    verify: (bloc) {
      expect(bloc.isPolling, isFalse);
      expect(bloc.state.sync.running, isFalse);
      expect(bloc.state.settings.value!.lastRun, _report);
    },
  );

  blocTest<SnipeItBloc, SnipeItState>(
    'a 409 for a run already in flight is a sync error, not a failed save',
    build: () => _bloc(repository),
    setUp: () => repository.syncFailure = const ApiException('A Snipe-IT sync is already running.', statusCode: 409),
    act: (bloc) => bloc.add(const SnipeItSyncRequested()),
    verify: (bloc) {
      expect(bloc.state.syncError, 'A Snipe-IT sync is already running.');
      expect(bloc.state.settings.error, isNull);
      expect(bloc.isPolling, isFalse);
    },
  );

  blocTest<SnipeItBloc, SnipeItState>(
    'loading the pickers keeps a Snipe failure apart from the settings',
    build: () => _bloc(repository),
    act: (bloc) async {
      bloc.add(const SnipeItOptionsRequested());
      await Future<void>.delayed(Duration.zero);
      repository.optionsFailure = const ApiException('Snipe-IT refused GET fields (401).', statusCode: 502);
      bloc.add(const SnipeItOptionsRequested());
    },
    verify: (bloc) {
      expect(bloc.state.options!.fields.single.dbColumnName, '_snipeit_memory_901');
      expect(bloc.state.optionsError, contains('401'));
      expect(bloc.state.settings.error, isNull);
    },
  );

  blocTest<SnipeItBloc, SnipeItState>(
    'Allow This Run Once arms the override',
    build: () => _bloc(repository),
    act: (bloc) => bloc.add(const SnipeItAllowNextRunRequested()),
    verify: (bloc) => expect(bloc.state.settings.value!.allowNextRun, isTrue),
  );

  blocTest<SnipeItBloc, SnipeItState>(
    'a save sends the update and reports it saved, and the token stays out of the event props',
    build: () => _bloc(repository),
    act: (bloc) => bloc.add(const SnipeItSaveRequested(SnipeItSettingsUpdate(
      url: 'https://snipe.example.com',
      token: 'made-up-token',
      enabled: true,
      dryRun: true,
      laptopCategoryId: null,
      desktopCategoryId: null,
      tabletCategoryId: null,
      fieldsetId: null,
      fieldMap: {},
      tabletPatterns: [],
    ))),
    verify: (bloc) {
      expect(bloc.state.settings.saved, isTrue);
      expect(repository.saved!.token, 'made-up-token');
      expect(repository.saved!.props.toString(), isNot(contains('made-up-token')));
    },
  );

  testWidgets('the page lays out with a dry-run plan, and Save sends a blank token as null to keep the stored one',
      (tester) async {
    repository.stored = _settings(
      lastRun: const SnipeItRunReport(
        atUtc: null,
        dryRun: true,
        succeeded: true,
        error: null,
        hosts: 2,
        matched: 1,
        notInSnipe: 1,
        updated: 1,
        unchanged: 0,
        failed: 0,
        breaker: SnipeItBreaker(changed: 1, matched: 1, limitPercent: 10, tripped: true, overridden: false),
        skipped: [SnipeItSkip('PC-0003', 'SERIAL0003', 'Ambiguous: 2 Snipe-IT assets hold this serial.')],
        failures: [],
        warnings: [],
        plan: [
          SnipeItPlannedAsset(
            hostname: 'PC-0001',
            serial: 'SERIAL0001',
            assetId: 101,
            action: 'update',
            changes: [SnipeItFieldChange('RAM', '8 GB', '16 GB')],
          ),
        ],
        planTruncated: false,
        notInSnipeHosts: [SnipeItNotInSnipe('PC-NEW', 'SERIAL0099', null)],
      ),
    );
    tester.view.physicalSize = const Size(1600, 3000);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: Scaffold(
        body: BlocProvider(
          create: (_) => _bloc(repository)..add(const SnipeItRequested()),
          child: const SnipeItForm(),
        ),
      ),
    ));
    await tester.pumpAndSettle();

    expect(tester.takeException(), isNull);
    expect(find.text('WHAT A REAL RUN WOULD CHANGE'), findsOneWidget);
    expect(find.text('16 GB'), findsOneWidget);
    expect(find.textContaining('Ambiguous'), findsOneWidget);
    expect(find.textContaining('tripped'), findsOneWidget);
    expect(find.text('NOT IN SNIPE-IT (1)'), findsOneWidget);
    expect(find.text('PC-NEW'), findsOneWidget);
    expect(find.text('SERIAL0099'), findsOneWidget);
    expect(find.text('Snipe-IT numbers new asset tags itself'), findsNothing);

    await tester.ensureVisible(find.text('Save Settings'));
    await tester.tap(find.text('Save Settings'));
    await tester.pumpAndSettle();
    expect(repository.saved!.token, isNull);
    expect(repository.saved!.tabletPatterns, ['Surface Pro']);
  });

  testWidgets('a paste adds its networks to the table, lists the refused lines, and Save sends the table (IP-1137)',
      (tester) async {
    repository.stored = _settings();
    tester.view.physicalSize = const Size(1600, 4000);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: Scaffold(
        body: BlocProvider(
          create: (_) => _bloc(repository)..add(const SnipeItRequested()),
          child: const SnipeItForm(),
        ),
      ),
    ));
    await tester.pumpAndSettle();

    expect(tester.takeException(), isNull);
    expect(find.textContaining('No office internet addresses are saved'), findsWidgets);
    expect(find.text('No office networks yet.'), findsOneWidget);

    final pasteBox = find.ancestor(of: find.text('PASTE NETWORKS (NETWORK = LOCATION ID, ONE PER LINE)'), matching: find.byType(Column)).first;
    await tester.enterText(find.descendant(of: pasteBox, matching: find.byType(TextField)), '192.0.2.0/24 = 71\n10.1 = 5');
    await tester.ensureVisible(find.text('Add Pasted Lines'));
    await tester.tap(find.text('Add Pasted Lines'));
    await tester.pumpAndSettle();

    expect(repository.pasted, '192.0.2.0/24 = 71\n10.1 = 5');
    expect(find.text('No office networks yet.'), findsNothing);
    expect(find.text('Office A (id 71)'), findsOneWidget);
    expect(find.textContaining('Line 2: 10.1 = 5: not an IPv4 network'), findsOneWidget);

    await tester.ensureVisible(find.text('Save Settings'));
    await tester.tap(find.text('Save Settings'));
    await tester.pumpAndSettle();
    expect(repository.saved!.officeNetworks, const [SnipeItOfficeNetwork('192.0.2.0/24', 71, 'Office A')]);
  });
}
