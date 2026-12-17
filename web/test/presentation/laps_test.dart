import 'package:bloc_test/bloc_test.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/laps.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/laps_usecases.dart';
import 'package:kintsugi_web/presentation/laps/host_local_admin_panel.dart';
import 'package:kintsugi_web/presentation/laps/laps_cubits.dart';
import 'package:kintsugi_web/presentation/laps/laps_screen.dart';

// Made up: a real password never goes in this public repository.
const _password = 'Zx7-fake-password';

HostLocalAdmin _card({bool overdue = false}) => HostLocalAdmin(
      hostId: 'h1',
      hostname: 'pc-1',
      serialNumber: 'SERIAL-1',
      enabled: true,
      eligible: true,
      state: 'ok',
      account: 'ith-admin',
      lastRotatedUtc: DateTime.utc(2026, 12, 1),
      nextRotationUtc: DateTime.utc(2026, 12, 31),
      rotatePending: false,
      proof: 'logon',
      consolePath: 'local-ok',
      localAdmins: const ['ith-admin', 'bob'],
      legacyPresent: const ['itadmin'],
      lastReportUtc: DateTime.utc(2026, 12, 17),
      lastError: null,
      overdue: overdue,
      generations: [
        LocalAdminGeneration(generation: 'current', status: LocalAdminGenerationStatus.current, createdUtc: DateTime.utc(2026, 12, 1), accountName: 'ith-admin'),
        LocalAdminGeneration(generation: 'previous', status: LocalAdminGenerationStatus.previous, createdUtc: DateTime.utc(2026, 11, 1), accountName: 'ith-admin'),
      ],
    );

class _FakeRepository implements LapsRepository {
  Object? revealError;
  final reveals = <(String, String, String)>[];
  var rotations = 0;

  @override
  Future<LapsSettings> readSettings() async => const LapsSettings();

  @override
  Future<LapsSettings> updateSettings(LapsSettings settings) async => settings;

  @override
  Future<List<HostLocalAdmin>> fleet() async => [_card(overdue: true)];

  @override
  Future<HostLocalAdmin?> forHost(String hostId) async => _card();

  @override
  Future<void> rotateNow(String hostId) async => rotations++;

  @override
  Future<RevealedLocalAdminPassword> reveal(String hostId, String generation, String reason) async {
    if (revealError case final error?) throw error;
    reveals.add((hostId, generation, reason));
    return RevealedLocalAdminPassword(
      password: _password,
      account: 'ith-admin',
      generation: generation,
      rotatesBy: DateTime.utc(2026, 12, 19),
      announced: true,
    );
  }
}

void main() {
  late _FakeRepository repository;

  setUp(() => repository = _FakeRepository());
  tearDown(() => locator.reset());

  test('groups a password in fours', () {
    expect(groupPassword('abcdefghij'), 'abcd efgh ij');
    expect(groupPassword(''), '');
  });

  group('LocalAdminRevealCubit', () {
    blocTest<LocalAdminRevealCubit, LocalAdminRevealState>(
      'reveals once with the trimmed reason',
      build: () => LocalAdminRevealCubit(RevealLocalAdminPassword(repository), 'h1', 'current'),
      act: (cubit) async {
        await cubit.reveal('  Ticket 42  ');
        await cubit.reveal('Ticket 43');
      },
      expect: () => [
        const LocalAdminRevealState(busy: true),
        isA<LocalAdminRevealState>().having((s) => s.revealed?.password, 'password', _password),
        const LocalAdminRevealState(),
      ],
      verify: (_) => expect(repository.reveals, [('h1', 'current', 'Ticket 42')]),
    );

    blocTest<LocalAdminRevealCubit, LocalAdminRevealState>(
      'asks nothing of the server without a reason',
      build: () => LocalAdminRevealCubit(RevealLocalAdminPassword(repository), 'h1', 'current'),
      act: (cubit) => cubit.reveal(' ok '),
      expect: () => <LocalAdminRevealState>[],
      verify: (_) => expect(repository.reveals, isEmpty),
    );

    blocTest<LocalAdminRevealCubit, LocalAdminRevealState>(
      "shows the server's refusal",
      build: () {
        repository.revealError = const ApiException('Cloud KMS refused the request.', statusCode: 502);
        return LocalAdminRevealCubit(RevealLocalAdminPassword(repository), 'h1', 'current');
      },
      act: (cubit) => cubit.reveal('Ticket 42'),
      expect: () => [const LocalAdminRevealState(busy: true), const LocalAdminRevealState(error: 'Cloud KMS refused the request.')],
    );

    test('drops the password when the dialog closes, and never prints it', () async {
      final cubit = LocalAdminRevealCubit(RevealLocalAdminPassword(repository), 'h1', 'current');
      final states = <LocalAdminRevealState>[];
      final sub = cubit.stream.listen(states.add);
      await cubit.reveal('Ticket 42');
      expect('${cubit.state} ${cubit.state.revealed}', isNot(contains(_password)));

      await cubit.close();
      await sub.cancel();
      expect(states.last.revealed, isNull);
    });
  });

  testWidgets('the card reveals masked, shows for a minute only, copies, and rotates after a confirm', (tester) async {
    locator
      ..registerSingleton(GetHostLocalAdmin(repository))
      ..registerSingleton(RevealLocalAdminPassword(repository))
      ..registerSingleton(RotateLocalAdminNow(repository));
    tester.view.physicalSize = const Size(1400, 1000);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    String? copied;
    tester.binding.defaultBinaryMessenger.setMockMethodCallHandler(SystemChannels.platform, (call) async {
      if (call.method == 'Clipboard.setData') copied = (call.arguments as Map)['text'] as String?;
      return null;
    });

    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: const Scaffold(body: SingleChildScrollView(child: HostLocalAdminPanel(hostId: 'h1'))),
    ));
    await tester.pumpAndSettle();
    expect(find.text('ith-admin'), findsOneWidget);
    expect(find.text(_password), findsNothing);

    await tester.tap(find.byKey(const Key('laps-open-reveal')));
    await tester.pumpAndSettle();
    await tester.enterText(find.byKey(const Key('laps-reason')), 'Locked out of the laptop');
    await tester.pump();
    await tester.tap(find.byKey(const Key('laps-reveal')));
    await tester.pumpAndSettle();

    expect(repository.reveals, [('h1', 'current', 'Locked out of the laptop')]);
    expect(find.textContaining(_password), findsNothing, reason: 'masked until Show');
    await tester.tap(find.byKey(const Key('laps-show')));
    await tester.pump();
    expect(find.text(groupPassword(_password)), findsOneWidget);

    await tester.pump(lapsPasswordVisibleFor + const Duration(seconds: 1));
    expect(find.text(groupPassword(_password)), findsNothing, reason: 'hidden again after a minute');

    await tester.tap(find.byKey(const Key('laps-copy')));
    await tester.pumpAndSettle();
    expect(copied, _password);

    await tester.tap(find.byKey(const Key('laps-close')));
    await tester.pumpAndSettle();
    expect(find.textContaining('Zx7'), findsNothing);

    await tester.tap(find.byKey(const Key('laps-rotate')));
    await tester.pumpAndSettle();
    expect(repository.rotations, 0, reason: 'a confirm first');
    await tester.tap(find.byKey(const Key('laps-rotate-confirm')));
    await tester.pumpAndSettle();
    expect(repository.rotations, 1);
  });

  testWidgets('the fleet screen lists a host, marks it overdue, and highlights an admin that is not the managed one', (tester) async {
    locator.registerSingleton(GetLocalAdminFleet(repository));
    tester.view.physicalSize = const Size(1600, 1000);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);

    await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: LapsScreen())));
    await tester.pumpAndSettle();

    expect(find.text('pc-1'), findsOneWidget);
    expect(find.text('OVERDUE'), findsOneWidget);
    expect(find.text('bob'), findsOneWidget);
    expect(find.text('itadmin'), findsOneWidget);
    expect(find.textContaining(_password), findsNothing);
  });

  test('the panel is available only when its use case is registered', () {
    expect(HostLocalAdminPanel.available, isFalse);
    locator.registerSingleton(GetHostLocalAdmin(repository));
    expect(HostLocalAdminPanel.available, isTrue);
  });
}
