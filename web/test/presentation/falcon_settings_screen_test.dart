import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/data/models/settings_mapper.dart';
import 'package:kintsugi_web/domain/entities/falcon_repair_route.dart';
import 'package:kintsugi_web/domain/entities/settings.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/falcon_repair_route_usecases.dart';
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
  apiBaseUrl: '',
  isApiBaseUrlDefault: true,
  graceHours: 48,
  isConfigured: false,
);

/// The repair route's scope note on the screen (IP-1342): the two scopes, and no problem reported.
class _Scopes implements FalconRepairRouteRepository {
  @override
  Future<FalconRepairScopes> scopes() async => const FalconRepairScopes(required: ['Host groups: Write', 'Sensor update policies: Write']);

  @override
  noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

Future<_Repo> _open(WidgetTester tester, FalconSettings stored, {ApiException? failRead}) async {
  tester.view.physicalSize = const Size(1400, 2600);
  tester.view.devicePixelRatio = 1;
  addTearDown(tester.view.reset);
  final repo = _Repo(stored)..failRead = failRead;
  await locator.reset();
  locator
    ..registerSingleton(GetFalconSettings(repo))
    ..registerSingleton(UpdateFalconSettings(repo))
    ..registerSingleton(GetFalconRepairScopes(_Scopes()));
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
    expect(s.lastError, isNull);
    final failing = falconSettingsFromJson({'lastError': 'x', 'lastErrorUtc': '2026-12-22T01:00:00Z', 'lastConnectedUtc': '2026-12-22T00:00:00Z'});
    expect(failing.lastError, 'x');
    expect(failing.lastErrorUtc, isNotNull);
    expect(failing.lastConnectedUtc, isNotNull);
    expect(falconSettingsFromJson({}).graceHours, 48);
    expect(falconSettingsFromJson({}).isApiBaseUrlDefault, isTrue);
  });

  testWidgets('shows the stored values and never the secret', (tester) async {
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
    expect(find.text('No sync has run yet.'), findsNothing);
    expect(find.text('Remove the stored secret'), findsOneWidget);
  });

  testWidgets('saving sends a blank secret as null, the address that was typed, and the chosen browsers', (tester) async {
    final repo = await _open(tester, _fresh);
    await tester.enterText(find.widgetWithText(TextField, 'Required, for example https://api.eu-1.crowdstrike.com'), 'https://api.eu-1.crowdstrike.com');

    await tester.tap(find.text('Microsoft Edge'));
    await tester.pump();
    await _save(tester);

    expect(repo.sent!['clientSecret'], isNull);
    expect(repo.sent!['apiBaseUrl'], 'https://api.eu-1.crowdstrike.com');
    expect(repo.sent!['graceHours'], 48);
    expect(repo.sent!['browserUpdateApps'], ['edge']);
    expect(find.text('CrowdStrike settings saved.'), findsOneWidget);
  });

  testWidgets('a blank address is sent as it is, so the server can say to choose the region', (tester) async {
    final repo = await _open(tester, _fresh);
    repo.refuse = const ApiException('Choose your CrowdStrike cloud region: enter the API address.');

    await _save(tester);

    expect(find.textContaining('Choose your CrowdStrike cloud region'), findsOneWidget);
    expect(find.textContaining('Vulnerabilities: Read'), findsNothing);
  });

  testWidgets('shows the last connection error with its time', (tester) async {
    final when = DateTime.now().subtract(const Duration(minutes: 5));
    await _open(
      tester,
      FalconSettings(
        enabled: false,
        clientId: 'c',
        hasClientSecret: true,
        apiBaseUrl: 'https://api.crowdstrike.com',
        isApiBaseUrlDefault: false,
        graceHours: 48,
        isConfigured: true,
        lastError: 'CrowdStrike answered from another cloud region (api.eu-1.crowdstrike.com).',
        lastErrorUtc: when,
      ),
    );
    expect(find.textContaining('another cloud region (api.eu-1.crowdstrike.com).'), findsOneWidget);
    expect(find.textContaining('Connected'), findsNothing);
  });

  testWidgets('shows Connected, with how long ago, once a call has worked and no error is held', (tester) async {
    final when = DateTime.now().subtract(const Duration(minutes: 5));
    const base = FalconSettings(
      enabled: false,
      clientId: 'c',
      hasClientSecret: true,
      apiBaseUrl: 'https://api.crowdstrike.com',
      isApiBaseUrlDefault: false,
      graceHours: 48,
      isConfigured: true,
    );
    await _open(
      tester,
      FalconSettings(
        enabled: base.enabled,
        clientId: base.clientId,
        hasClientSecret: true,
        apiBaseUrl: base.apiBaseUrl,
        isApiBaseUrlDefault: false,
        graceHours: 48,
        isConfigured: true,
        lastConnectedUtc: when,
      ),
    );
    expect(find.textContaining('Connected'), findsOneWidget);
    expect(find.textContaining('another cloud region'), findsNothing);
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

  testWidgets('a refusal from the server stays on screen and nothing says saved', (tester) async {
    final repo = await _open(tester, _fresh);
    repo.refuse = const ApiException('The Falcon integration needs a client ID and a client secret before it can be enabled.');

    await _save(tester);

    expect(find.textContaining('needs a client ID'), findsOneWidget);
    expect(find.text('CrowdStrike settings saved.'), findsNothing);
  });
}
