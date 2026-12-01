import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/settings_mapper.dart';

/// `WarrantySettingsDto` as Settings > Warranty reads it. Placeholders only.
void main() {
  test('reads every field of settings that have run a lookup', () {
    final settings = warrantySettingsFromJson({
      'enabled': true,
      'hpClientId': 'hp-client',
      'hasHpClientSecret': true,
      'surfaceTenantId': '00000000-0000-0000-0000-000000000001',
      'surfaceClientId': '00000000-0000-0000-0000-000000000002',
      'hasSurfaceClientSecret': true,
      'hasSurfaceSubscriptionKey': false,
      'isHpConfigured': true,
      'isSurfaceConfigured': false,
      'snipeItUrl': 'https://snipe.example.com',
      'hasSnipeItToken': true,
      'isSnipeItConfigured': true,
      'surfaceEnrolledUtc': '2026-11-20T00:00:00+00:00',
      'lastRunUtc': '2026-12-01T03:00:00+00:00',
      'lastRunSummary': '12 found at HP, 3 not found.',
      'lastError': 'Microsoft answered 401.',
      'hostsWithWarrantyDate': 12,
    });

    expect(settings.enabled, isTrue);
    expect(settings.hpClientId, 'hp-client');
    expect(settings.hasHpClientSecret, isTrue);
    expect(settings.surfaceTenantId, '00000000-0000-0000-0000-000000000001');
    expect(settings.surfaceClientId, '00000000-0000-0000-0000-000000000002');
    expect(settings.hasSurfaceClientSecret, isTrue);
    expect(settings.hasSurfaceSubscriptionKey, isFalse);
    expect(settings.isHpConfigured, isTrue);
    expect(settings.isSurfaceConfigured, isFalse);
    expect(settings.snipeItUrl, 'https://snipe.example.com');
    expect(settings.hasSnipeItToken, isTrue);
    expect(settings.isSnipeItConfigured, isTrue);
    // dateTimeFromJson converts to local time for display; the instant is what must survive.
    expect(settings.surfaceEnrolledUtc!.toUtc(), DateTime.utc(2026, 11, 20));
    expect(settings.lastRunUtc!.toUtc(), DateTime.utc(2026, 12, 1, 3));
    expect(settings.lastRunSummary, '12 found at HP, 3 not found.');
    expect(settings.lastError, 'Microsoft answered 401.');
    expect(settings.hostsWithWarrantyDate, 12);
  });

  test('settings never saved read as off, unconfigured and never run', () {
    final settings = warrantySettingsFromJson({});

    expect(settings.enabled, isFalse);
    expect(settings.hpClientId, isNull);
    expect(settings.hasHpClientSecret, isFalse);
    expect(settings.hasSurfaceClientSecret, isFalse);
    expect(settings.hasSurfaceSubscriptionKey, isFalse);
    expect(settings.isHpConfigured, isFalse);
    expect(settings.isSurfaceConfigured, isFalse);
    expect(settings.snipeItUrl, isNull);
    expect(settings.isSnipeItConfigured, isFalse);
    expect(settings.surfaceEnrolledUtc, isNull);
    expect(settings.lastRunUtc, isNull);
    expect(settings.lastError, isNull);
    expect(settings.hostsWithWarrantyDate, 0);
  });
}
