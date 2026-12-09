import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/falcon_settings.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/falcon_usecases.dart';
import 'package:kintsugi_web/presentation/settings/falcon_card.dart';

class _Repo implements FalconSettingsRepository {
  _Repo(this.settings, {this.syncError});
  FalconSettings settings;
  final ApiException? syncError;
  int syncs = 0;

  @override
  Future<FalconSettings> read() async => settings;

  @override
  Future<FalconSettings> update({
    required bool enabled,
    required String clientId,
    required String clientSecret,
    required bool clearClientSecret,
  }) async =>
      settings;

  @override
  Future<FalconSettings> syncNow() async {
    syncs++;
    if (syncError != null) throw syncError!;
    return settings;
  }
}

const _configured = FalconSettings(enabled: true, clientId: 'id', hasClientSecret: true, isConfigured: true);

Future<_Repo> _open(WidgetTester tester, _Repo repo) async {
  tester.view.physicalSize = const Size(1200, 1600);
  tester.view.devicePixelRatio = 1;
  addTearDown(tester.view.reset);
  locator
    ..registerSingleton(GetFalconSettings(repo))
    ..registerSingleton(UpdateFalconSettings(repo))
    ..registerSingleton(SyncFalconNow(repo));
  await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: SingleChildScrollView(child: FalconCard()))));
  await tester.pumpAndSettle();
  return repo;
}

void main() {
  tearDown(() => locator.reset());

  testWidgets('the hint names every permission the one client needs', (tester) async {
    await _open(tester, _Repo(_configured));

    expect(find.textContaining('"Vulnerabilities" and "Hosts"'), findsOneWidget);
    expect(find.textContaining('Sensor Download: Read'), findsOneWidget);
    expect(find.textContaining('Hosts: Write'), findsOneWidget);
    expect(find.textContaining('Nothing is written'), findsNothing);
  });

  testWidgets('a set-up card that never synced says so and offers Sync now', (tester) async {
    final repo = await _open(tester, _Repo(_configured));

    expect(find.textContaining('No sync has run yet'), findsOneWidget);
    await tester.tap(find.text('Sync now'));
    await tester.pumpAndSettle();

    expect(repo.syncs, 1);
  });

  testWidgets('a sync already running shows the 409 message and keeps the card usable', (tester) async {
    final repo = await _open(tester, _Repo(_configured, syncError: const ApiException('A CrowdStrike sync is already running.', statusCode: 409)));

    await tester.tap(find.text('Sync now'));
    await tester.pumpAndSettle();

    expect(find.textContaining('already running'), findsOneWidget);
    await tester.tap(find.text('Sync now'));
    await tester.pumpAndSettle();
    expect(repo.syncs, 2);
  });

  testWidgets('Sync now is off until the client is set up', (tester) async {
    final repo = await _open(
      tester,
      _Repo(const FalconSettings(enabled: false, clientId: null, hasClientSecret: false, isConfigured: false)),
    );

    await tester.tap(find.text('Sync now'), warnIfMissed: false);
    await tester.pumpAndSettle();

    expect(repo.syncs, 0);
  });
}
