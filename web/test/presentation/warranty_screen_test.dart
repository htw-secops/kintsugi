import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/settings.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/settings_usecases.dart';
import 'package:kintsugi_web/presentation/settings/warranty_screen.dart';

class _FakeSettings implements WarrantySettingsRepository {
  _FakeSettings(this.stored);

  WarrantySettings stored;
  WarrantySettingsUpdate? saved;
  ApiException? failure;
  int reads = 0;

  @override
  Future<WarrantySettings> read() async {
    reads++;
    return stored;
  }

  @override
  Future<WarrantySettings> update(WarrantySettingsUpdate update) async {
    if (failure != null) throw failure!;
    saved = update;
    stored = WarrantySettings(
      enabled: update.enabled,
      hpClientId: update.hpClientId,
      hasHpClientSecret: stored.hasHpClientSecret || update.hpClientSecret != null,
      surfaceTenantId: update.surfaceTenantId,
      surfaceClientId: update.surfaceClientId,
      hasSurfaceClientSecret: stored.hasSurfaceClientSecret || update.surfaceClientSecret != null,
      hasSurfaceSubscriptionKey: stored.hasSurfaceSubscriptionKey || update.surfaceSubscriptionKey != null,
      isHpConfigured: true,
      isSurfaceConfigured: stored.isSurfaceConfigured,
      snipeItUrl: update.snipeItUrl,
      hasSnipeItToken: stored.hasSnipeItToken || update.snipeItToken != null,
      hostsWithWarrantyDate: stored.hostsWithWarrantyDate,
    );
    return stored;
  }
}

const _never = WarrantySettings(
  enabled: false,
  hasHpClientSecret: false,
  hasSurfaceClientSecret: false,
  hasSurfaceSubscriptionKey: false,
  isHpConfigured: false,
  isSurfaceConfigured: false,
  hostsWithWarrantyDate: 0,
);

/// Settings > Warranty: the HP and Surface credentials, the secrets kept write-only, and the last lookup.
void main() {
  late _FakeSettings repository;

  tearDown(() => locator.reset());

  Future<void> pump(WidgetTester tester, WarrantySettings stored) async {
    repository = _FakeSettings(stored);
    locator
      ..registerSingleton(GetWarrantySettings(repository))
      ..registerSingleton(UpdateWarrantySettings(repository));
    tester.view.physicalSize = const Size(1400, 1600);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(
      MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: WarrantySettingsScreen())),
    );
    await tester.pumpAndSettle();
  }

  List<TextField> fields(WidgetTester tester) => tester.widgetList<TextField>(find.byType(TextField)).toList();

  testWidgets('shows the stored IDs, keeps every secret blank and obscured, and the last lookup with its error',
      (tester) async {
    await pump(
      tester,
      WarrantySettings(
        enabled: true,
        hpClientId: 'hp-client',
        hasHpClientSecret: true,
        surfaceTenantId: 'tenant-1',
        surfaceClientId: 'client-1',
        hasSurfaceClientSecret: true,
        hasSurfaceSubscriptionKey: false,
        isHpConfigured: true,
        isSurfaceConfigured: false,
        surfaceEnrolledUtc: DateTime.utc(2026, 11, 20, 12),
        lastRunUtc: DateTime.utc(2026, 12, 1, 3),
        lastRunSummary: '12 found at HP.',
        lastError: 'Microsoft answered 401.',
        hostsWithWarrantyDate: 12,
      ),
    );

    // HP: client ID, secret. Surface: tenant, client, secret, subscription key. Snipe-IT: address, token.
    final all = fields(tester);
    expect(all.map((f) => f.controller!.text), ['hp-client', '', 'tenant-1', 'client-1', '', '', '', '']);
    expect(all.map((f) => f.obscureText), [false, true, false, false, true, true, false, true]);
    expect(all.map((f) => f.decoration?.hintText), [
      null,
      'Stored — leave blank to keep it',
      null,
      null,
      'Stored — leave blank to keep it',
      null,
      null,
      null,
    ]);

    expect(find.text('MICROSOFT SURFACE'), findsOneWidget);
    expect(find.textContaining('developers.hp.com'), findsOneWidget);
    expect(find.textContaining('Intune-enrolled'), findsOneWidget);
    expect(find.text('Not configured, so Microsoft Surface is skipped.'), findsOneWidget);
    expect(find.text('Not configured, so HP is skipped.'), findsNothing);

    expect(find.text('12 found at HP.'), findsOneWidget);
    expect(find.text('Microsoft answered 401.'), findsOneWidget);
    expect(find.text('Surface enrolled'), findsOneWidget);
    expect(find.text('12 hosts have a warranty date'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('settings never saved say each vendor is skipped and no lookup has run', (tester) async {
    await pump(tester, _never);

    expect(find.text('Not configured, so HP is skipped.'), findsOneWidget);
    expect(find.text('Not configured, so Microsoft Surface is skipped.'), findsOneWidget);
    expect(find.text('Not configured, so Snipe-IT is skipped.'), findsOneWidget);
    expect(find.text('Never'), findsOneWidget);
    expect(find.text('0 hosts have a warranty date'), findsOneWidget);
    expect(fields(tester).every((f) => f.decoration?.hintText == null), isTrue, reason: 'nothing is stored');
  });

  testWidgets('Save sends the edited values, a blank secret as null to keep it, and clears what was typed',
      (tester) async {
    await pump(tester, _never);

    final boxes = find.byType(TextField);
    await tester.enterText(boxes.at(0), ' hp-client ');
    await tester.enterText(boxes.at(1), 'hp-secret');
    await tester.enterText(boxes.at(2), 'tenant-1');
    await tester.enterText(boxes.at(3), 'client-1');
    await tester.enterText(boxes.at(6), ' https://snipe.example.com ');
    await tester.enterText(boxes.at(7), 'snipe-token');
    await tester.ensureVisible(find.text('Look up warranty end dates'));
    await tester.tap(find.text('Look up warranty end dates'));
    await tester.ensureVisible(find.text('Save Settings'));
    await tester.tap(find.text('Save Settings'));
    await tester.pumpAndSettle();

    final saved = repository.saved!;
    expect(saved.enabled, isTrue);
    expect(saved.hpClientId, 'hp-client');
    expect(saved.hpClientSecret, 'hp-secret');
    expect(saved.surfaceTenantId, 'tenant-1');
    expect(saved.surfaceClientId, 'client-1');
    expect(saved.surfaceClientSecret, isNull);
    expect(saved.surfaceSubscriptionKey, isNull);
    expect(saved.snipeItUrl, 'https://snipe.example.com');
    expect(saved.snipeItToken, 'snipe-token');
    expect(find.text('Settings saved.'), findsOneWidget);
    expect(fields(tester)[7].controller!.text, isEmpty, reason: 'the token leaves the form once saved');

    // The secret left the form, and the box now says one is stored.
    final hpSecret = fields(tester)[1];
    expect(hpSecret.controller!.text, isEmpty);
    expect(hpSecret.decoration?.hintText, 'Stored — leave blank to keep it');

    final before = repository.reads;
    await tester.tap(find.text('Refresh Status'));
    await tester.pumpAndSettle();
    expect(repository.reads, before + 1);
  });

  testWidgets('a validation failure lands under the field that caused it', (tester) async {
    await pump(tester, _never);
    repository.failure = const ApiException('Validation failed.', statusCode: 400, validationErrors: {
      'SurfaceTenantId': ['The directory (tenant) ID must be a GUID.'],
    });

    await tester.ensureVisible(find.text('Save Settings'));
    await tester.tap(find.text('Save Settings'));
    await tester.pumpAndSettle();

    expect(fields(tester)[2].decoration?.errorText, 'The directory (tenant) ID must be a GUID.');
    expect(find.text('Validation failed.'), findsNothing, reason: 'the field says it; no banner repeats it');
  });
}
