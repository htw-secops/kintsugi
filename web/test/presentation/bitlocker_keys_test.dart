import 'package:bloc_test/bloc_test.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/bitlocker_key.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/bitlocker_key_usecases.dart';
import 'package:kintsugi_web/presentation/bitlocker/bitlocker_cubits.dart';
import 'package:kintsugi_web/presentation/bitlocker/bitlocker_key_lookup_dialog.dart';
import 'package:kintsugi_web/presentation/bitlocker/host_bitlocker_keys_panel.dart';
import 'package:kintsugi_web/presentation/hosts/hosts_filters.dart';

// Made up: real key IDs and recovery passwords never go in this public repository.
const _password = '111111-222222-333333-444444-555555-666666-777777-888888';

BitLockerKey _key({String id = 'k1', bool current = true, bool removed = false, String? revealedBy, bool rotationPending = false}) =>
    BitLockerKey(
      id: id,
      hostId: removed ? null : 'h1',
      hostname: 'pc-1',
      serialNumber: 'SERIAL-1',
      mountPoint: 'C:',
      protectorId: '{11111111-2222-3333-4444-555555555555}',
      firstEscrowedUtc: DateTime.utc(2026, 12, 1),
      lastSeenUtc: DateTime.utc(2026, 12, 11),
      current: current,
      supersededUtc: current ? null : DateTime.utc(2026, 12, 5),
      hostRemoved: removed,
      lastRevealedUtc: revealedBy == null ? null : DateTime.utc(2026, 12, 10),
      lastRevealedBy: revealedBy,
      rotationPending: rotationPending,
    );

class _FakeRepository implements BitLockerKeyRepository {
  List<BitLockerKey> keys = [_key()];
  Object? revealError;
  final reveals = <(String, String)>[];
  final searches = <String>[];

  @override
  Future<List<BitLockerKey>> forHost(String hostId) async => keys;

  @override
  Future<List<BitLockerKey>> find(String search) async {
    searches.add(search);
    return keys;
  }

  @override
  Future<RevealedBitLockerKey> reveal(String id, String reason) async {
    if (revealError case final error?) throw error;
    reveals.add((id, reason));
    keys = [_key(revealedBy: 'admin@example.com')];
    return RevealedBitLockerKey(id: id, protectorId: '{11111111-2222-3333-4444-555555555555}', recoveryPassword: _password);
  }
}

void main() {
  late _FakeRepository repository;

  setUp(() => repository = _FakeRepository());
  tearDown(() => locator.reset());

  group('BitLockerRevealCubit', () {
    blocTest<BitLockerRevealCubit, BitLockerRevealState>(
      'reveals once with the trimmed reason',
      build: () => BitLockerRevealCubit(RevealBitLockerKey(repository), 'k1'),
      act: (cubit) async {
        await cubit.reveal('  Ticket 42  ');
        await cubit.reveal('Ticket 43');
      },
      expect: () => [
        const BitLockerRevealState(busy: true),
        isA<BitLockerRevealState>().having((s) => s.revealed?.recoveryPassword, 'password', _password),
        // Closing (bloc_test closes it) drops the password.
        const BitLockerRevealState(),
      ],
      verify: (_) => expect(repository.reveals, [('k1', 'Ticket 42')]),
    );

    blocTest<BitLockerRevealCubit, BitLockerRevealState>(
      'asks nothing of the server without a reason',
      build: () => BitLockerRevealCubit(RevealBitLockerKey(repository), 'k1'),
      act: (cubit) => cubit.reveal(' ok '),
      expect: () => <BitLockerRevealState>[],
      verify: (_) => expect(repository.reveals, isEmpty),
    );

    blocTest<BitLockerRevealCubit, BitLockerRevealState>(
      "shows the server's refusal",
      build: () {
        repository.revealError = const ApiException('This recovery key cannot be decrypted.', statusCode: 409);
        return BitLockerRevealCubit(RevealBitLockerKey(repository), 'k1');
      },
      act: (cubit) => cubit.reveal('Ticket 42'),
      expect: () => [
        const BitLockerRevealState(busy: true),
        const BitLockerRevealState(error: 'This recovery key cannot be decrypted.'),
      ],
    );

    test('drops the password when the dialog closes, and never prints it', () async {
      final cubit = BitLockerRevealCubit(RevealBitLockerKey(repository), 'k1');
      final states = <BitLockerRevealState>[];
      final sub = cubit.stream.listen(states.add);
      await cubit.reveal('Ticket 42');
      expect(cubit.state.revealed, isNotNull);
      expect('${cubit.state} ${cubit.state.revealed}', allOf(isNot(contains(_password)), isNot(contains('333333'))));

      await cubit.close();
      await sub.cancel();
      expect(states.last.revealed, isNull);
    });
  });

  group('BitLockerLookupCubit', () {
    blocTest<BitLockerLookupCubit, BitLockerLookupState>(
      'searches by what was typed, trimmed, and refuses a search too short to be a lookup',
      build: () => BitLockerLookupCubit(FindBitLockerKeys(repository)),
      act: (cubit) async {
        await cubit.search('ab');
        await cubit.search(' 11111111 ');
      },
      expect: () => [
        isA<BitLockerLookupState>().having((s) => s.error, 'error', contains('at least 3')),
        isA<BitLockerLookupState>().having((s) => s.busy, 'busy', isTrue),
        BitLockerLookupState(search: '11111111', results: [_key()]),
      ],
      verify: (_) => expect(repository.searches, ['11111111']),
    );

    blocTest<BitLockerLookupCubit, BitLockerLookupState>(
      'refresh runs the last search again',
      build: () => BitLockerLookupCubit(FindBitLockerKeys(repository)),
      act: (cubit) async {
        await cubit.search('pc-1');
        await cubit.refresh();
      },
      verify: (_) => expect(repository.searches, ['pc-1', 'pc-1']),
    );
  });

  testWidgets('the lookup finds a removed host\'s key and reveals it after a reason, once, copyable', (tester) async {
    repository.keys = [_key(removed: true)];
    locator
      ..registerSingleton(FindBitLockerKeys(repository))
      ..registerSingleton(RevealBitLockerKey(repository));
    tester.view.physicalSize = const Size(1600, 1000);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    String? copied;
    tester.binding.defaultBinaryMessenger.setMockMethodCallHandler(SystemChannels.platform, (call) async {
      if (call.method == 'Clipboard.setData') copied = (call.arguments as Map)['text'] as String?;
      return null;
    });

    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: Scaffold(body: Builder(builder: (context) => TextButton(onPressed: () => showBitLockerKeyLookupDialog(context), child: const Text('open')))),
    ));
    await tester.tap(find.text('open'));
    await tester.pumpAndSettle();
    await tester.enterText(find.byKey(const Key('bitlocker-search')), '11111111');
    await tester.tap(find.byKey(const Key('bitlocker-search-go')));
    await tester.pumpAndSettle();

    expect(find.text('11111111'), findsWidgets);
    expect(find.text('SERIAL-1 · removed'), findsOneWidget);

    await tester.tap(find.byKey(const Key('bitlocker-reveal-k1')));
    await tester.pumpAndSettle();
    expect(tester.widget<ButtonStyleButton>(find.descendant(of: find.byKey(const Key('bitlocker-reveal')), matching: find.byWidgetPredicate((w) => w is ButtonStyleButton))).onPressed, isNull,
        reason: 'no reason, no reveal');
    expect(find.text(_password), findsNothing);

    await tester.enterText(find.byKey(const Key('bitlocker-reason')), 'Recovery screen after a BIOS update');
    await tester.pump();
    await tester.tap(find.byKey(const Key('bitlocker-reveal')));
    await tester.pumpAndSettle();

    expect(find.text(_password), findsOneWidget);
    expect(find.byKey(const Key('bitlocker-clipboard-note')), findsOneWidget, reason: 'the password comes with the clipboard note');
    expect(repository.reveals, [('k1', 'Recovery screen after a BIOS update')]);
    expect(find.byKey(const Key('bitlocker-reveal')), findsNothing, reason: 'one reveal per dialog');
    await tester.tap(find.byKey(const Key('bitlocker-copy')));
    await tester.pumpAndSettle();
    expect(copied, _password);

    await tester.tap(find.byKey(const Key('bitlocker-close')));
    await tester.pumpAndSettle();
    expect(find.text(_password), findsNothing);
    expect(find.text('admin@example.com'), findsOneWidget, reason: 'the lookup re-reads the row after a reveal');
  });

  testWidgets('the host panel lists the keys and says when none is escrowed', (tester) async {
    repository.keys = [_key(), _key(id: 'k2', current: false)];
    expect(HostBitLockerKeysPanel.available, isFalse);
    locator.registerSingleton(GetHostBitLockerKeys(repository));
    tester.view.physicalSize = const Size(1400, 900);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);

    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: const Scaffold(body: SingleChildScrollView(child: HostBitLockerKeysPanel(hostId: 'h1', notEscrowed: false))),
    ));
    await tester.pumpAndSettle();
    expect(find.text('CURRENT'), findsOneWidget);
    expect(find.text('SUPERSEDED'), findsOneWidget);
    expect(find.textContaining('Key not escrowed'), findsNothing);

    repository.keys = [];
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: const Scaffold(body: SingleChildScrollView(child: HostBitLockerKeysPanel(key: ValueKey('h2'), hostId: 'h2', notEscrowed: true))),
    ));
    await tester.pumpAndSettle();
    expect(find.textContaining('Key not escrowed'), findsOneWidget);
  });

  testWidgets('a revealed key the PC still has reads Rotation pending until it is superseded', (tester) async {
    repository.keys = [
      _key(revealedBy: 'admin@example.com', rotationPending: true),
      _key(id: 'k2', current: false, revealedBy: 'admin@example.com'),
    ];
    locator.registerSingleton(GetHostBitLockerKeys(repository));
    tester.view.physicalSize = const Size(1400, 900);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);

    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: const Scaffold(body: SingleChildScrollView(child: HostBitLockerKeysPanel(hostId: 'h1', notEscrowed: false))),
    ));
    await tester.pumpAndSettle();
    expect(find.text('ROTATION PENDING'), findsOneWidget);
    expect(find.text('SUPERSEDED'), findsOneWidget);
    expect(find.text('CURRENT'), findsNothing);
  });

  test('the Recovery key filter tells a missing key from one that does not apply', () {
    HostSummary host(RecoveryKeyEscrow? escrow) => HostSummary(
          id: 'h',
          hostname: 'pc',
          serialNumber: 's',
          operatingSystem: 'Windows 11 Pro',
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
          recoveryKeyEscrow: escrow,
        );
    expect(HostFilterField.recoveryKey.valueOf(host(RecoveryKeyEscrow.missing)), 'Not escrowed');
    expect(HostFilterField.recoveryKey.valueOf(host(RecoveryKeyEscrow.escrowed)), 'Escrowed');
    expect(HostFilterField.recoveryKey.valueOf(host(null)), 'Not applicable');
  });
}
