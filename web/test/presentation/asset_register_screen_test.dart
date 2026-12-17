import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/settings.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/settings_usecases.dart';
import 'package:kintsugi_web/presentation/settings/asset_register_screen.dart';

class _FakeRegister implements AssetRegisterRepository {
  _FakeRegister(this.stored);

  AssetRegisterSettings stored;
  Map<String, Object?>? saved;
  ApiException? refuseSave;
  AssetRegisterPullResult? pullResult;
  int reads = 0;
  int pulls = 0;

  @override
  Future<AssetRegisterSettings> read() async {
    reads++;
    return stored;
  }

  @override
  Future<AssetRegisterSettings> update({
    required bool enabled,
    required String? endpointUrl,
    required String? healthAudience,
    required List<String> healthCallers,
    required List<String> horizonCallers,
    required List<String> kevCallers,
    required List<String> removalCallers,
  }) async {
    if (refuseSave != null) throw refuseSave!;
    saved = {
      'enabled': enabled,
      'endpointUrl': endpointUrl,
      'healthAudience': healthAudience,
      'healthCallers': healthCallers,
      'horizonCallers': horizonCallers,
      'kevCallers': kevCallers,
      'removalCallers': removalCallers,
    };
    stored = AssetRegisterSettings(
      enabled: enabled,
      endpointUrl: endpointUrl,
      healthAudience: healthAudience,
      healthCallers: healthCallers,
      horizonCallers: horizonCallers,
      kevCallers: kevCallers,
      removalCallers: removalCallers,
    );
    return stored;
  }

  @override
  Future<AssetRegisterPullResult?> pull() async {
    pulls++;
    return pullResult;
  }
}

/// Settings > Asset Register: four settings, the last pull read-only, and "Pull now".
void main() {
  late _FakeRegister repository;

  tearDown(() => locator.reset());

  Future<void> pump(WidgetTester tester, AssetRegisterSettings stored) async {
    repository = _FakeRegister(stored);
    locator
      ..registerSingleton(GetAssetRegisterSettings(repository))
      ..registerSingleton(UpdateAssetRegisterSettings(repository))
      ..registerSingleton(PullAssetRegister(repository));
    tester.view.physicalSize = const Size(1400, 1600);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(
      MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: AssetRegisterSettingsScreen())),
    );
    await tester.pumpAndSettle();
  }

  List<String?> fieldValues(WidgetTester tester) =>
      tester.widgetList<TextField>(find.byType(TextField)).map((f) => f.controller?.text).toList();

  testWidgets('shows the stored settings and a failing pull with its error', (tester) async {
    await pump(
      tester,
      AssetRegisterSettings(
        enabled: true,
        endpointUrl: 'https://register.example.com/v1/register',
        healthAudience: 'https://kintsugi.example.com/health',
        healthCallers: const ['reader@project.example.com', 'other@project.example.com'],
        horizonCallers: const [],
        kevCallers: const [],
        removalCallers: const [],
        lastPullUtc: DateTime.utc(2026, 12, 1, 0, 40),
        lastPullStatus: 'error',
        lastPullCount: 0,
        lastError: 'The register answered 401.',
        heldCount: 850,
      ),
    );

    expect(fieldValues(tester), [
      'https://register.example.com/v1/register',
      'https://kintsugi.example.com/health',
      'reader@project.example.com\nother@project.example.com',
      '',
      '',
      '',
    ]);
    expect(find.text('ERROR'), findsOneWidget);
    expect(find.text('The register answered 401.'), findsOneWidget);
    expect(find.text('850'), findsOneWidget);
    expect(find.textContaining('fewer than half the records held'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('says the token audience is the register URL exactly, and that no callers refuses everyone',
      (tester) async {
    await pump(tester, const AssetRegisterSettings(enabled: false));

    expect(find.textContaining("The token's audience is this URL, exactly as saved here"), findsOneWidget);
    expect(find.textContaining('Empty refuses everyone'), findsOneWidget);
    // The removal list says what its callers can do: uninstall an agent from an end-user device.
    expect(find.text('MAY REMOVE HOSTS (DEVICE DECOMMISSION)'), findsOneWidget);
    expect(find.textContaining('uninstall its agent from any end-user device by serial'), findsOneWidget);
    expect(find.text('No pull yet'), findsOneWidget);
    expect(find.text('Never'), findsOneWidget);
  });

  testWidgets('Save sends the edited values, one caller per line', (tester) async {
    await pump(tester, const AssetRegisterSettings(enabled: false));

    final fields = find.byType(TextField);
    await tester.enterText(fields.at(0), ' https://register.example.com/v1/register ');
    await tester.enterText(fields.at(1), 'https://kintsugi.example.com/health');
    await tester.enterText(fields.at(2), 'reader@project.example.com\n\n other@project.example.com \n');
    await tester.enterText(fields.at(3), ' horizon@project.example.com ');
    await tester.enterText(fields.at(4), ' kev@project.example.com ');
    await tester.enterText(fields.at(5), ' decommission@project.example.com ');
    await tester.tap(find.text('Pull from the asset register'));
    await tester.tap(find.text('Save Settings'));
    await tester.pumpAndSettle();

    expect(repository.saved, {
      'enabled': true,
      'endpointUrl': 'https://register.example.com/v1/register',
      'healthAudience': 'https://kintsugi.example.com/health',
      'healthCallers': ['reader@project.example.com', 'other@project.example.com'],
      'horizonCallers': ['horizon@project.example.com'],
      'kevCallers': ['kev@project.example.com'],
      'removalCallers': ['decommission@project.example.com'],
    });
    expect(find.text('Settings saved.'), findsOneWidget);
  });

  testWidgets("a 400's field errors appear under their boxes", (tester) async {
    await pump(tester, const AssetRegisterSettings(enabled: false));
    repository.refuseSave = const ApiException('One or more validation errors occurred.', statusCode: 400, validationErrors: {
      'EndpointUrl': ['The register URL must be https.'],
      'HealthAudience': ['The audience must be a URL.'],
      'HealthCallers[1]': ['"nope" is not an email address.'],
      'RemovalCallers[0]': ['"nah" is not an email address.'],
    });

    await tester.tap(find.text('Save Settings'));
    await tester.pumpAndSettle();

    expect(find.text('The register URL must be https.'), findsOneWidget);
    expect(find.text('The audience must be a URL.'), findsOneWidget);
    expect(find.text('"nope" is not an email address.'), findsOneWidget);
    expect(find.text('"nah" is not an email address.'), findsOneWidget);
    expect(find.text('Settings saved.'), findsNothing);
    // Field errors, so no general alert repeating the summary.
    expect(find.text('One or more validation errors occurred.'), findsNothing);
  });

  testWidgets('Pull now pulls, says what it got, and re-reads the status', (tester) async {
    await pump(tester, const AssetRegisterSettings(enabled: true, endpointUrl: 'https://register.example.com/v1/register'));
    repository.pullResult = const AssetRegisterPullResult(status: 'ok', count: 850);
    final before = repository.reads;

    await tester.tap(find.text('Pull now'));
    await tester.pumpAndSettle();

    expect(repository.pulls, 1);
    expect(find.text('Pulled 850 asset records.'), findsOneWidget);
    expect(repository.reads, before + 1);
  });

  testWidgets('Pull now on a register switched off here, or one that failed, says so', (tester) async {
    await pump(tester, const AssetRegisterSettings(enabled: false));

    await tester.tap(find.text('Pull now'));
    await tester.pumpAndSettle();
    expect(find.textContaining('switched off here, so nothing was pulled'), findsOneWidget);

    repository.pullResult = const AssetRegisterPullResult(status: 'error', count: 0, error: 'Short pull: 12 of 850.');
    await tester.tap(find.text('Pull now'));
    await tester.pumpAndSettle();
    expect(find.text('Short pull: 12 of 850. Nothing changed: every record is kept.'), findsOneWidget);
  });
}
