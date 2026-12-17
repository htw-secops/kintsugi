import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/settings_mapper.dart';
import 'package:kintsugi_web/domain/entities/settings.dart';

/// `GET`/`PUT /api/admin/asset-register` and `POST .../pull` as Settings > Asset Register reads them.
/// Placeholders only.
void main() {
  test('reads every field of a register that has pulled', () {
    final settings = assetRegisterSettingsFromJson({
      'enabled': true,
      'endpointUrl': 'https://register.example.com/v1/register',
      'healthAudience': 'https://kintsugi.example.com/api/integration/v1/host-health',
      'healthCallers': ['reader@project.example.com', 'other@project.example.com'],
      'horizonCallers': ['horizon@project.example.com'],
      'kevCallers': ['kev@project.example.com'],
      'removalCallers': ['decommission@project.example.com'],
      'lastPullUtc': '2026-12-01T00:40:00+00:00',
      'lastPullStatus': 'error',
      'lastPullCount': 0,
      'lastError': 'The register answered 401.',
      'heldCount': 850,
    });

    expect(settings.enabled, isTrue);
    expect(settings.endpointUrl, 'https://register.example.com/v1/register');
    expect(settings.healthAudience, 'https://kintsugi.example.com/api/integration/v1/host-health');
    expect(settings.healthCallers, ['reader@project.example.com', 'other@project.example.com']);
    expect(settings.horizonCallers, ['horizon@project.example.com']);
    expect(settings.kevCallers, ['kev@project.example.com']);
    expect(settings.removalCallers, ['decommission@project.example.com']);
    // dateTimeFromJson converts to local time for display; the instant is what must survive.
    expect(settings.lastPullUtc!.toUtc(), DateTime.utc(2026, 12, 1, 0, 40));
    expect(settings.lastPullStatus, 'error');
    expect(settings.lastPullCount, 0);
    expect(settings.lastError, 'The register answered 401.');
    expect(settings.heldCount, 850);
  });

  test('a register never set up has nothing, and refuses every host-health caller', () {
    final settings = assetRegisterSettingsFromJson({
      'enabled': false,
      'endpointUrl': null,
      'healthAudience': null,
      'healthCallers': [],
      'lastPullUtc': null,
      'lastPullStatus': null,
      'lastPullCount': null,
      'lastError': null,
      'heldCount': 0,
    });

    expect(settings, const AssetRegisterSettings(enabled: false));
    expect(settings.healthCallers, isEmpty);
    expect(settings.horizonCallers, isEmpty);
    expect(settings.kevCallers, isEmpty);
    expect(settings.removalCallers, isEmpty);
  });

  test('reads a pull result, and a null body as "not enabled"', () {
    expect(
      assetRegisterPullResultFromJson({'status': 'ok', 'count': 850, 'error': null}),
      const AssetRegisterPullResult(status: 'ok', count: 850),
    );
    expect(
      assetRegisterPullResultFromJson({'status': 'error', 'count': 0, 'error': 'Short pull: 12 of 850.'}),
      const AssetRegisterPullResult(status: 'error', count: 0, error: 'Short pull: 12 of 850.'),
    );
    expect(assetRegisterPullResultFromJson(null), isNull);
  });
}
