import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/widgets/buttons.dart';
import 'package:kintsugi_web/domain/entities/application.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/application_usecases.dart';
import 'package:kintsugi_web/presentation/patch_health/patch_health_model.dart';
import 'package:kintsugi_web/presentation/patch_health/patch_now_dialog.dart';

/// Stands in for the server: one forced-run request per operating-system name, which a test can make fail.
class _Applications implements ApplicationRepository {
  final sent = <String, List<String>>{};
  final failing = <String>{};

  @override
  Future<ForcedPatchRunResult> forcePatchRuns({
    required String applicationName,
    required String platform,
    required List<String> hostNames,
  }) async {
    if (failing.contains(applicationName)) throw const ApiException('the server is busy');
    sent[applicationName] = hostNames;
    return ForcedPatchRunResult(requested: hostNames.length, notRequested: const []);
  }

  @override
  noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

HealthItem _item(String host, String os) => HealthItem(
      key: host,
      kind: HealthKind.osUpdate,
      hostId: host,
      hostname: host,
      operatingSystem: os,
      subject: 's',
      cause: 'Updates waiting',
      explanation: '',
      suggestedFix: '',
      tries: 0,
      since: null,
      details: null,
      osUpdatePending: true,
    );

void main() {
  late _Applications applications;
  ForcedPatchRunResult? answer;
  var closed = false;

  Future<void> open(WidgetTester tester) async {
    answer = null;
    closed = false;
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: Builder(
        builder: (context) => TextButton(
          onPressed: () async {
            answer = await showPatchNowDialog(context, [_item('win1', 'Windows 11'), _item('lin1', 'Ubuntu 24.04')]);
            closed = true;
          },
          child: const Text('open'),
        ),
      ),
    ));
    await tester.tap(find.text('open'));
    await tester.pumpAndSettle();
  }

  setUp(() {
    applications = _Applications();
    locator.registerSingleton(RequestForcedPatchRuns(applications));
  });
  tearDown(() => locator.reset());

  testWidgets('a mixed selection sends one request per system, each under its own name', (tester) async {
    await open(tester);
    await tester.tap(find.widgetWithText(PrimaryButton, 'Patch 2 hosts now'));
    await tester.pumpAndSettle();

    expect(applications.sent, {'Windows': ['win1'], 'Linux': ['lin1']});
    expect(closed, isTrue);
    expect(answer?.requested, 2);
  });

  testWidgets('when Linux fails after Windows was queued, it says which, and Close keeps what was queued', (tester) async {
    applications.failing.add('Linux');
    await open(tester);
    await tester.tap(find.widgetWithText(PrimaryButton, 'Patch 2 hosts now'));
    await tester.pumpAndSettle();

    expect(closed, isFalse, reason: 'the dialog stays open and says what happened');
    expect(find.textContaining('Queued for Windows hosts (1)'), findsOneWidget);
    expect(find.textContaining('Not queued for Linux hosts: the server is busy'), findsOneWidget);

    // Pressing again sends only what is missing.
    applications.failing.clear();
    applications.sent.clear();
    await tester.tap(find.widgetWithText(PrimaryButton, 'Patch 2 hosts now'));
    await tester.pumpAndSettle();
    expect(applications.sent, {'Linux': ['lin1']});
    expect(answer?.requested, 2);
  });

  testWidgets('Close after a partial send returns what was queued', (tester) async {
    applications.failing.add('Linux');
    await open(tester);
    await tester.tap(find.widgetWithText(PrimaryButton, 'Patch 2 hosts now'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Close'));
    await tester.pumpAndSettle();

    expect(closed, isTrue);
    expect(answer?.requested, 1);
  });

  testWidgets('when nothing was queued the error stands alone and Cancel returns null', (tester) async {
    applications.failing.addAll(['Windows', 'Linux']);
    await open(tester);
    await tester.tap(find.widgetWithText(PrimaryButton, 'Patch 2 hosts now'));
    await tester.pumpAndSettle();
    expect(find.text('the server is busy'), findsOneWidget);
    await tester.tap(find.text('Cancel'));
    await tester.pumpAndSettle();
    expect(answer, isNull);
    expect(closed, isTrue);
  });
}
