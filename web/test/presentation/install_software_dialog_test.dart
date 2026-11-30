import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/widgets/buttons.dart';
import 'package:kintsugi_web/data/models/software_mapper.dart';
import 'package:kintsugi_web/domain/entities/application.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/software_title.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/software_usecases.dart';
import 'package:kintsugi_web/presentation/host_activity/install_software_dialog.dart';

/// The host page's Install software dialog against a stand-in for `/api/admin/software/hosts/{id}`.
class _Software implements SoftwareRepository {
  _Software(this.titles);

  final List<HostSoftwareTitle> titles;
  final installs = <String>[];
  ApiException? refuse;
  int requested = 1;

  /// When set, an install waits for it, so a test can close the dialog while the request is out.
  Completer<void>? hold;

  @override
  Future<List<HostSoftwareTitle>> forHost(String hostId) async => titles;

  @override
  Future<ForcedPatchRunResult> installOnHost(String id, String hostId) async {
    if (refuse case final error?) throw error;
    installs.add('$id@$hostId');
    await hold?.future;
    return ForcedPatchRunResult(requested: requested, notRequested: const []);
  }

  @override
  noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

/// The DTO as the server sends it, read through the real mapper so the wire names are tested too.
HostSoftwareTitle _title(String id, String name, String state, {String script = 'Ready', bool assigned = true, String? manager}) =>
    hostSoftwareTitleFromJson({
      'id': id,
      'name': name,
      'packageManager': manager,
      'mode': 'SelfService',
      'assigned': assigned,
      'state': state,
      'scriptState': script,
    });

void main() {
  late _Software software;
  String? sent;

  tearDown(() => locator.reset());

  Future<void> open(WidgetTester tester, List<HostSoftwareTitle> titles) async {
    software = _Software(titles);
    sent = null;
    locator
      ..registerSingleton(GetHostSoftware(software))
      ..registerSingleton(InstallSoftwareOnHost(software));
    tester.view.physicalSize = const Size(1400, 1200);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);

    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: Scaffold(
        body: Builder(
          builder: (context) => TextButton(
            onPressed: () async => sent = await showInstallSoftwareDialog(context, hostId: 'h1', hostname: 'HTW-3FPP'),
            child: const Text('open'),
          ),
        ),
      ),
    ));
    await tester.tap(find.text('open'));
    await tester.pumpAndSettle();
  }

  bool enabled(WidgetTester tester, String id) =>
      tester.widget<SecondaryButton>(find.byKey(Key('install-$id'))).onPressed != null;

  test('the mapper reads every state by name, and an unknown one as null', () {
    expect(
      [for (final s in HostSoftwareState.values) hostSoftwareStateFromJson(s.wireName)],
      HostSoftwareState.values,
    );
    expect(hostSoftwareStateFromJson('SomethingNew'), isNull);
  });

  testWidgets('Install is offered only where it can do something, and sends that title for this host', (tester) async {
    await open(tester, [
      _title('a', 'HTW Capture', 'NotInstalled', assigned: false),
      _title('b', 'Zoom', 'Installed'),
      _title('c', 'Greenshot', 'NotApplicable', manager: 'winget'),
      _title('d', 'Unsigned App', 'NotInstalled', script: 'Unsigned'),
      _title('e', 'Broken App', 'Failed'),
    ]);

    expect(find.textContaining('not assigned to this host'), findsOneWidget);
    expect(find.textContaining('This host does not have winget.'), findsOneWidget);
    expect(find.textContaining('Script unsigned'), findsOneWidget);
    expect([for (final id in ['a', 'b', 'c', 'd', 'e']) enabled(tester, id)], [true, false, false, false, true]);
    expect(find.text('Retry'), findsOneWidget);

    await tester.tap(find.byKey(const Key('install-a')));
    await tester.pumpAndSettle();

    expect(software.installs, ['a@h1']);
    expect(sent, 'HTW Capture');
    expect(find.text('Install software on HTW-3FPP'), findsNothing);
  });

  testWidgets('a refusal stays in the dialog, and so does a host that did not take the request', (tester) async {
    await open(tester, [_title('a', 'HTW Capture', 'NotInstalled')]);

    software.refuse = const ApiException("'HTW Capture' is already installed on HTW-3FPP.", statusCode: 400);
    await tester.tap(find.byKey(const Key('install-a')));
    await tester.pumpAndSettle();
    expect(find.text("'HTW Capture' is already installed on HTW-3FPP."), findsOneWidget);

    software
      ..refuse = null
      ..requested = 0;
    await tester.tap(find.byKey(const Key('install-a')));
    await tester.pumpAndSettle();
    expect(find.textContaining('did not take the request'), findsOneWidget);
    expect(sent, isNull);
  });

  testWidgets('closing the dialog while an install is out leaves the page beneath it alone', (tester) async {
    await open(tester, [_title('a', 'HTW Capture', 'NotInstalled')]);
    software.hold = Completer<void>();

    await tester.tap(find.byKey(const Key('install-a')));
    await tester.pump();
    await tester.tap(find.text('Close'));
    await tester.pump();
    software.hold!.complete();
    await tester.pumpAndSettle();

    expect(software.installs, ['a@h1']);
    expect(find.text('open'), findsOneWidget);
    expect(sent, isNull);
  });

  testWidgets('no titles for the host says where to add one', (tester) async {
    await open(tester, const []);

    expect(find.textContaining('Add one on the Software screen'), findsOneWidget);
  });
}
