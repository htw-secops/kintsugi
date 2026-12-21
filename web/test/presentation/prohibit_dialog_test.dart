import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/widgets/buttons.dart';
import 'package:kintsugi_web/data/models/software_mapper.dart';
import 'package:kintsugi_web/domain/entities/software_title.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/software_usecases.dart';
import 'package:kintsugi_web/presentation/applications/widgets/prohibit_dialog.dart';

/// The Prohibit dialog against a stand-in for `/api/admin/software/prohibit-preview` and `/prohibit`.
class _Software implements SoftwareRepository {
  _Software(this.preview);

  final ProhibitPreview preview;
  final prohibits = <String>[];
  ApiException? refuse;
  String? researchNote;

  @override
  Future<ProhibitPreview> prohibitPreview(String applicationName) async => preview;

  @override
  Future<SoftwareOverview> prohibit(String applicationName, String operatingSystem) async {
    if (refuse case final error?) throw error;
    prohibits.add('$applicationName|$operatingSystem');
    return SoftwareOverview(titles: const [], secrets: const [], researchNote: researchNote);
  }

  @override
  noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

/// A preview as the server sends it, read through the real mapper so the wire names are tested too.
ProhibitPreview _preview({String? refusal, List<Map<String, Object?>> options = const []}) =>
    prohibitPreviewFromJson({'applicationName': 'Example Assistant', 'refusal': refusal, 'options': options});

Map<String, Object?> _winget({int hosts = 374, int covered = 336, int outside = 38, String script = 'Ready', String? existing}) => {
      'operatingSystem': 'Windows',
      'hostCount': hosts,
      'source': 'packageManager',
      'packageManager': 'winget',
      'packageId': 'Example.Assistant',
      'coveredHostCount': covered,
      'outsideHostCount': outside,
      'scriptState': script,
      'existingTitleId': existing,
    };

Map<String, Object?> _custom(String os, int hosts, {String script = 'Missing'}) => {
      'operatingSystem': os,
      'hostCount': hosts,
      'source': 'custom',
      'packageManager': null,
      'packageId': null,
      'coveredHostCount': hosts,
      'outsideHostCount': 0,
      'scriptState': script,
      'existingTitleId': null,
    };

/// What a custom title with no script is told (IP-1296): the server starts the research when this is confirmed.
const _draftsNow = 'Kintsugi drafts a removal script now; review and sign it on Software when it is ready.';

void main() {
  late _Software software;
  bool? result;

  tearDown(() => locator.reset());

  Future<void> open(WidgetTester tester, ProhibitPreview preview, {ApiException? refuse}) async {
    software = _Software(preview)..refuse = refuse;
    result = null;
    locator
      ..registerSingleton(GetProhibitPreview(software))
      ..registerSingleton(ProhibitApplication(software));
    tester.view.physicalSize = const Size(1400, 1200);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);

    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: Scaffold(
        body: Builder(
          builder: (context) => TextButton(
            onPressed: () async => result = await showProhibitDialog(context, applicationName: 'Example Assistant'),
            child: const Text('open'),
          ),
        ),
      ),
    ));
    await tester.tap(find.text('open'));
    await tester.pumpAndSettle();
  }

  testWidgets('a refusal shows its sentence and a Close button only', (tester) async {
    await open(tester, _preview(refusal: 'Kintsugi cannot remove itself.'));

    expect(find.text('Kintsugi cannot remove itself.'), findsOneWidget);
    expect(find.text('Close'), findsOneWidget);
    expect(find.byType(PrimaryButton), findsNothing);
    expect(find.byType(RadioListTile<String>), findsNothing);

    await tester.tap(find.text('Close'));
    await tester.pumpAndSettle();
    expect(result, isFalse);
  });

  testWidgets('one OS from a package manager: no radios, names the manager and id, Ready', (tester) async {
    await open(tester, _preview(options: [_winget(outside: 0, covered: 374)]));

    expect(find.byType(RadioListTile<String>), findsNothing);
    expect(find.text('Removes Example Assistant with winget\'s signed script (Example.Assistant) from 374 PCs.'), findsOneWidget);
    expect(find.text('Removal starts at each PC\'s next hourly check-in.'), findsOneWidget);
    expect(find.text('Prohibit on Windows'), findsOneWidget);

    await tester.tap(find.text('Prohibit on Windows'));
    await tester.pumpAndSettle();

    expect(software.prohibits, ['Example Assistant|Windows']);
    expect(result, isTrue);
    expect(find.byType(AlertDialog), findsNothing);
  });

  testWidgets('several OSs: a radio each with its host count, the busiest chosen, and the choice is what is sent', (tester) async {
    await open(tester, _preview(options: [_custom('Windows', 3), _custom('macOS', 12), _custom('Linux', 1)]));

    expect(find.byType(RadioListTile<String>), findsNWidgets(3));
    expect(find.text('macOS (12 PCs)'), findsOneWidget);
    expect(find.text('Linux (1 PC)'), findsOneWidget);
    expect(find.text('Removes Example Assistant with its own script from 12 PCs.'), findsOneWidget);
    expect(find.text(_draftsNow), findsOneWidget);
    expect(find.text('Prohibit on macOS'), findsOneWidget);

    await tester.tap(find.text('Linux (1 PC)'));
    await tester.pumpAndSettle();
    expect(find.text('Prohibit on Linux'), findsOneWidget);

    await tester.tap(find.text('Prohibit on Linux'));
    await tester.pumpAndSettle();
    expect(software.prohibits, ['Example Assistant|Linux']);
  });

  testWidgets('hosts outside the manager are counted, with a way to the Software screen', (tester) async {
    await open(tester, _preview(options: [_winget()]));

    expect(find.textContaining('38 PCs have it installed outside winget'), findsOneWidget);
    expect(find.text('Removes Example Assistant with winget\'s signed script (Example.Assistant) from 336 PCs.'), findsOneWidget);
    expect(find.text('Open Software'), findsOneWidget);
  });

  testWidgets('an existing title replaces the confirm button with a link to the Software screen', (tester) async {
    await open(tester, _preview(options: [_winget(outside: 0, covered: 374, existing: 'abc')]));

    expect(find.text('Already a Windows software title.'), findsOneWidget);
    expect(find.text('Open Software'), findsOneWidget);
    expect(find.text('Prohibit on Windows'), findsNothing);
  });

  for (final (state, text) in [
    ('Unsigned', 'Nothing is removed until the script is signed. Sign it on Upgrade Scripts.'),
    ('NoActionMode', 'The signed script predates removal support; take and sign a new one on Upgrade Scripts.'),
    ('Missing', 'There is no script yet; run Find Upgrade Paths first.'),
    ('Quarantined', 'Nothing is removed until the script is ready.'),
  ]) {
    testWidgets('scriptState $state says what it means, and is never read as Ready', (tester) async {
      await open(tester, _preview(options: [_winget(outside: 0, covered: 374, script: state)]));

      expect(find.text(text), findsOneWidget);
      expect(find.text('Removal starts at each PC\'s next hourly check-in.'), findsNothing);
    });
  }

  testWidgets('a custom title with no script says Kintsugi drafts the removal script, and not the old advice', (tester) async {
    await open(tester, _preview(options: [_custom('Windows', 2)]));

    expect(find.text(_draftsNow), findsOneWidget);
    expect(find.text('There is no script yet; run Find Upgrade Paths first.'), findsNothing);
    expect(find.text('Removal starts at each PC\'s next hourly check-in.'), findsNothing);
  });

  testWidgets('a package-manager title with no script keeps the old advice: nothing is drafted for it', (tester) async {
    await open(tester, _preview(options: [_winget(outside: 0, covered: 374, script: 'Missing')]));

    expect(find.text('There is no script yet; run Find Upgrade Paths first.'), findsOneWidget);
    expect(find.text(_draftsNow), findsNothing);
  });

  testWidgets('confirming closes the dialog as before, and says nothing when the research started', (tester) async {
    await open(tester, _preview(options: [_custom('Windows', 2)]));

    await tester.tap(find.text('Prohibit on Windows'));
    await tester.pumpAndSettle();

    expect(software.prohibits, ['Example Assistant|Windows']);
    expect(result, isTrue);
    expect(find.byType(AlertDialog), findsNothing);
    expect(find.byType(SnackBar), findsNothing);
  });

  testWidgets('when the server says the research did not start, the dialog still closes and the sentence is shown', (tester) async {
    const note = 'Research for the removal script did not start: one is already running for this application.';
    await open(tester, _preview(options: [_custom('Windows', 2)]));
    software.researchNote = note;

    await tester.tap(find.text('Prohibit on Windows'));
    await tester.pumpAndSettle();

    expect(result, isTrue);
    expect(find.byType(AlertDialog), findsNothing);
    expect(find.text(note), findsOneWidget);
  });

  testWidgets('a custom Unsigned script points at this row\'s Review and sign', (tester) async {
    await open(tester, _preview(options: [_custom('Windows', 2, script: 'Unsigned')]));

    expect(find.text('Nothing is removed until the script is signed. Sign it from this row\'s Review and sign.'), findsOneWidget);
  });

  testWidgets('a refusal or 409 from the server shows above the buttons and keeps the dialog open', (tester) async {
    await open(
      tester,
      _preview(options: [_winget(outside: 0, covered: 374)]),
      refuse: const ApiException('\'Example Assistant\' is already a software title for pm:winget on end-user devices.', statusCode: 409),
    );

    await tester.tap(find.text('Prohibit on Windows'));
    await tester.pumpAndSettle();

    expect(find.textContaining('is already a software title'), findsOneWidget);
    expect(find.byType(AlertDialog), findsOneWidget);
    expect(find.text('Prohibit on Windows'), findsOneWidget);
    expect(result, isNull);
  });
}
