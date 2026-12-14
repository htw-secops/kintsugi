import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/data/models/settings_mapper.dart';
import 'package:kintsugi_web/domain/entities/settings.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/settings_usecases.dart';
import 'package:kintsugi_web/presentation/settings/falcon_screen.dart';

class _Repo implements FalconSettingsRepository {
  _Repo(this.stored);
  FalconSettings stored;
  Map<String, Object?>? sent;
  ApiException? refuse;

  ApiException? failRead;

  @override
  Future<FalconSettings> read() async => failRead == null ? stored : throw failRead!;

  @override
  Future<FalconSettings> update({
    required bool enabled,
    required String? clientId,
    required String? clientSecret,
    required bool clearClientSecret,
    required String? apiBaseUrl,
    required int? graceHours,
    required List<String>? browserUpdateApps,
  }) async {
    if (refuse != null) throw refuse!;
    sent = {
      'enabled': enabled,
      'clientId': clientId,
      'clientSecret': clientSecret,
      'clearClientSecret': clearClientSecret,
      'apiBaseUrl': apiBaseUrl,
      'graceHours': graceHours,
      'browserUpdateApps': browserUpdateApps,
    };
    return stored;
  }
}

const _fresh = FalconSettings(
  enabled: false,
  clientId: '',
  hasClientSecret: false,
  apiBaseUrl: 'https://api.crowdstrike.com',
  isApiBaseUrlDefault: true,
  graceHours: 48,
  isConfigured: false,
);

Future<_Repo> _open(WidgetTester tester, FalconSettings stored, {ApiException? failRead}) async {
  tester.view.physicalSize = const Size(1400, 2600);
  tester.view.devicePixelRatio = 1;
  addTearDown(tester.view.reset);
  final repo = _Repo(stored)..failRead = failRead;
  await locator.reset();
  locator
    ..registerSingleton(GetFalconSettings(repo))
    ..registerSingleton(UpdateFalconSettings(repo));
  await tester.pumpWidget(const MaterialApp(home: Scaffold(body: FalconSettingsScreen())));
  await tester.pumpAndSettle();
  return repo;
}

Future<void> _save(WidgetTester tester) async {
  await tester.tap(find.text('Save'));
  await tester.pumpAndSettle();
}

void main() {
  test('the mapper reads the DTO and defaults what an older server leaves out', () {
    final s = falconSettingsFromJson({
      'enabled': true,
      'clientId': 'abc',
      'hasClientSecret': true,
      'apiBaseUrl': 'https://api.us-2.crowdstrike.com',
      'isApiBaseUrlDefault': false,
      'graceHours': 24,
      'lastSyncStatus': 'ok',
      'lastSyncFindings': 12,
      'browserUpdateApps': ['edge'],
    });

    expect(s.graceHours, 24);
    expect(s.lastSyncFindings, 12);
    expect(s.browserUpdateApps, ['edge']);
    expect(falconSettingsFromJson({}).graceHours, 48);
    expect(falconSettingsFromJson({}).isApiBaseUrlDefault, isTrue);
  });

  testWidgets('shows the stored values, never the secret, and says no sync has run', (tester) async {
    await _open(
      tester,
      const FalconSettings(
        enabled: true,
        clientId: 'client-1',
        hasClientSecret: true,
        apiBaseUrl: 'https://api.us-2.crowdstrike.com',
        isApiBaseUrlDefault: false,
        graceHours: 24,
        isConfigured: true,
      ),
    );

    expect(find.text('client-1'), findsOneWidget);
    expect(find.text('https://api.us-2.crowdstrike.com'), findsOneWidget);
    expect(find.text('24'), findsOneWidget);
    expect(find.text('No sync has run yet.'), findsOneWidget);
    expect(find.text('Remove the stored secret'), findsOneWidget);
  });

  testWidgets('saving sends a blank secret as null, an untouched default address as empty, and the chosen browsers', (tester) async {
    final repo = await _open(tester, _fresh);

    await tester.tap(find.text('Microsoft Edge'));
    await tester.pump();
    await _save(tester);

    expect(repo.sent!['clientSecret'], isNull);
    expect(repo.sent!['apiBaseUrl'], '');
    expect(repo.sent!['graceHours'], 48);
    expect(repo.sent!['browserUpdateApps'], ['edge']);
    expect(find.text('CrowdStrike settings saved.'), findsOneWidget);
  });

  testWidgets('a failed load leaves Save off, so the empty form cannot overwrite the stored settings', (tester) async {
    final repo = await _open(tester, _fresh, failRead: const ApiException('The server did not answer.'));

    expect(find.text('The server did not answer.'), findsOneWidget);
    await _save(tester);

    expect(repo.sent, isNull);
    expect(find.text('CrowdStrike settings saved.'), findsNothing);
  });

  testWidgets('a secret that was just saved leaves the field', (tester) async {
    await _open(tester, _fresh);
    await tester.enterText(find.widgetWithText(TextField, 'Required'), 'new-secret');

    await _save(tester);

    expect(find.text('CrowdStrike settings saved.'), findsOneWidget);
    expect(find.text('new-secret'), findsNothing);
  });

  testWidgets('the secret field is hidden, takes paste only, and its text is not exposed to assistive tools', (tester) async {
    final semantics = tester.ensureSemantics();
    await _open(tester, _fresh);
    await tester.enterText(find.widgetWithText(TextField, 'Required'), 'top-secret-value');
    await tester.pump();

    final field = tester.widget<TextField>(find.widgetWithText(TextField, 'Required'));
    expect(field.obscureText, isTrue);
    expect(field.enableSuggestions, isFalse);
    expect(field.autocorrect, isFalse);
    expect(field.enableIMEPersonalizedLearning, isFalse);
    expect(field.autofillHints, isEmpty);
    expect(field.contextMenuBuilder, isNotNull);

    // What a screen reader or a browser agent reads: dots, never the secret.
    final node = tester.getSemantics(find.descendant(of: find.widgetWithText(TextField, 'Required'), matching: find.byType(EditableText)));
    expect(node.value, isNot(contains('top-secret-value')));
    expect(node.flagsCollection.isObscured, isTrue);
    // The client ID is not a secret and stays an ordinary field.
    final id = tester.widgetList<TextField>(find.byType(TextField)).first;
    expect(id.obscureText, isFalse);
    expect(id.contextMenuBuilder, isNull);
    semantics.dispose();
  });

  testWidgets('a grace period that is not a number is refused here, not sent as keep-the-old-value', (tester) async {
    final repo = await _open(tester, _fresh);

    await tester.enterText(find.widgetWithText(TextField, '48'), 'twelve');
    await _save(tester);

    expect(repo.sent, isNull);
    expect(find.text('Enter a whole number of hours.'), findsOneWidget);
  });

  testWidgets('a refusal from the server stays on screen and nothing says saved', (tester) async {
    final repo = await _open(tester, _fresh);
    repo.refuse = const ApiException('The Falcon integration needs a client ID and a client secret before it can be enabled.');

    await _save(tester);

    expect(find.textContaining('needs a client ID'), findsOneWidget);
    expect(find.text('CrowdStrike settings saved.'), findsNothing);
  });

  testWidgets('a failed last sync shows its error and says the held findings are kept', (tester) async {
    await _open(
      tester,
      FalconSettings(
        enabled: true,
        clientId: 'c',
        hasClientSecret: true,
        apiBaseUrl: 'https://api.crowdstrike.com',
        isApiBaseUrlDefault: true,
        graceHours: 48,
        isConfigured: true,
        lastSyncUtc: DateTime.utc(2026, 12, 9),
        lastSyncStatus: 'error',
        lastError: 'Falcon did not answer',
      ),
    );

    expect(find.textContaining('Falcon did not answer'), findsOneWidget);
    expect(find.textContaining('already held are kept'), findsOneWidget);
  });
}
