import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/platform/page_navigator.dart';
import 'package:kintsugi_web/core/router/app_router.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/kev_coverage_mapper.dart';
import 'package:kintsugi_web/domain/entities/kev_coverage_gaps.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/vulnerability_usecases.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/kev_coverage_dialog.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/kev_coverage_notice.dart';

import '../support/kev_coverage.dart';

class _Repository implements KevCoverageGapsRepository {
  int reads = 0;
  late Future<KevCoverageGaps> Function() respond;

  @override
  Future<KevCoverageGaps> read() {
    reads++;
    return respond();
  }
}

class _Navigator extends Fake implements PageNavigator {
  final opened = <String>[];

  @override
  void openAppRouteInNewTab(String route) => opened.add(route);
}

KevCoverageGaps _review(List<KevCoverageGap> items, {bool available = true, bool registerCurrent = true}) {
  final now = DateTime.now().toUtc();
  return KevCoverageGaps(
    available: available,
    registerCurrent: registerCurrent,
    syncedAtUtc: available ? now : null,
    validUntilUtc: available ? now.add(const Duration(minutes: 15)) : null,
    items: items,
  );
}

KevCoverageGap _managed(
  int number, {
  bool held = false,
  List<String> candidates = const ['CVE-2026-12345', 'CVE-2026-23456'],
}) => KevCoverageGap(
  hostId: 'host-$number',
  hostname: 'workstation-$number',
  serial: 'EXAMPLE-$number',
  platform: 'Windows',
  agentVersion: '1.2.3',
  lastSeenUtc: DateTime.utc(2026, 12, 17),
  reasons: held ? const ['held', 'unmapped', 'unverified_version', 'future_reason'] : const ['stale_inventory'],
  heldFindings: held ? 1 : 0,
  candidateCves: held ? candidates : const [],
  examples: held ? const ['Example browser'] : const [],
);

const _registerOnly = KevCoverageGap(
  hostId: null,
  hostname: null,
  serial: 'REGISTER-01',
  platform: null,
  agentVersion: null,
  lastSeenUtc: null,
  reasons: ['missing_agent'],
  heldFindings: 0,
  candidateCves: [],
  examples: [],
);

void main() {
  late _Repository repository;
  late _Navigator navigator;

  setUp(() {
    repository = _Repository();
    navigator = _Navigator();
    locator
      ..registerSingleton(GetKevCoverageGaps(repository))
      ..registerSingleton<PageNavigator>(navigator);
  });

  tearDown(() => locator.reset());

  Future<void> open(WidgetTester tester, {Size size = const Size(1100, 850)}) async {
    tester.view.physicalSize = size;
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(
      MaterialApp(
        theme: AppTheme.light(),
        home: Scaffold(
          body: Builder(
            builder: (context) =>
                TextButton(onPressed: () => showKevCoverageReview(context), child: const Text('Open review')),
          ),
        ),
      ),
    );
    await tester.tap(find.text('Open review'));
    await tester.pump();
  }

  Future<void> press(WidgetTester tester, Finder target) async {
    await tester.ensureVisible(target);
    await tester.pumpAndSettle();
    await tester.tap(target);
    await tester.pumpAndSettle();
  }

  testWidgets('shows earlier checks as verification work on a narrow screen', (tester) async {
    const candidate = 'CVE-2026-12345';
    repository.respond = () async => _review([
      const KevCoverageGap(
        hostId: 'device',
        hostname: 'Workstation',
        serial: 'SERIAL',
        platform: 'Windows',
        agentVersion: '1.0',
        lastSeenUtc: null,
        reasons: ['no_assessment', 'last_known', 'unverified_version'],
        heldFindings: 0,
        candidateCves: [candidate],
        storedChecks: KevStoredChecks(9, 1, 0, [candidate]),
        examples: ['Example app 1.0'],
      ),
    ]);
    await open(tester, size: const Size(390, 844));
    await tester.pumpAndSettle();
    expect(find.textContaining('No current assessment'), findsOneWidget);
    expect(find.textContaining('Earlier inventory · Apps 9 · Operating systems 1'), findsOneWidget);
    expect(find.textContaining('Candidate CVEs · $candidate'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('summarises earlier checks separately from the live total', (tester) async {
    final coverage = kevCoverageFromJson({
      ...kevCoverageJson(),
      'historyCheckedWindowsBuilds': 3,
      'applicationsWithoutRule': 5,
      'screenedApplications': 250,
      'assessedApplicationsWithoutMapping': 37,
      'unidentifiedApplications': 42,
      'lastKnownOnlyDevices': 3,
      'lastKnownApplications': 10,
      'lastKnownOperatingSystems': 2,
      'observedPackages': 9,
    });
    await tester.pumpWidget(
      MaterialApp(
        theme: AppTheme.light(),
        home: Scaffold(
          body: SingleChildScrollView(
            child: SizedBox(width: 310, child: KevCoverageNotice(coverage: coverage)),
          ),
        ),
      ),
    );
    expect(find.textContaining('44 of 48 managed devices'), findsOneWidget);
    expect(find.textContaining('3 devices with earlier evidence only'), findsOneWidget);
    expect(find.textContaining('5 apps had no matching rule'), findsOneWidget);
    expect(find.textContaining('37 apps assessed without a saved mapping'), findsOneWidget);
    expect(find.textContaining('250 of 250 reported apps'), findsOneWidget);
    expect(find.textContaining('42 still need product identification'), findsOneWidget);
    expect(find.textContaining('9 additional packages'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('loads on demand, retries an error and expires a previously current empty review', (tester) async {
    final pending = Completer<KevCoverageGaps>();
    repository.respond = () => pending.future;
    await open(tester);
    expect(find.byType(LinearProgressIndicator), findsOneWidget);
    pending.completeError(const ApiException('Could not fetch coverage.'));
    await tester.pumpAndSettle();
    expect(find.text('Could not fetch coverage.'), findsOneWidget);
    expect(find.textContaining('No managed device gaps'), findsNothing);

    repository.respond = () async => _review([]);
    await press(tester, find.text('Retry'));
    expect(repository.reads, 2);
    expect(find.text('No managed device gaps were reported.'), findsOneWidget);

    await tester.pump(const Duration(minutes: 16));
    expect(find.textContaining('No managed device gaps'), findsNothing);
    expect(find.textContaining('KEV assessment unavailable or expired'), findsOneWidget);
    expect(find.text('Managed devices (0)'), findsNothing);

    repository.respond = () async => _review([], available: false, registerCurrent: false);
    await press(tester, find.byTooltip('Refresh coverage review'));
    expect(find.textContaining('Enrolment has not been assessed'), findsOneWidget);
    expect(find.text('Register only (0)'), findsNothing);
    await press(tester, find.text('Register only'));
    expect(find.text('Register enrolment has not been assessed.'), findsOneWidget);
    expect(find.textContaining('No register-only entries'), findsNothing);
    await press(tester, find.byType(CloseButton));
  });

  testWidgets('filters the entire managed list locally, including candidate CVEs and future reasons', (tester) async {
    repository.respond = () async =>
        _review([for (var i = 1; i <= 10; i++) _managed(i), _managed(11, held: true), _registerOnly]);
    await open(tester);
    await tester.pumpAndSettle();
    expect(find.text('Showing 1–10 of 11'), findsOneWidget);
    expect(find.text('workstation-11'), findsNothing);
    await press(tester, find.byTooltip('Next page'));
    expect(find.text('Showing 11–11 of 11'), findsOneWidget);
    expect(find.text('workstation-11'), findsOneWidget);
    expect(find.text('REGISTER-01'), findsNothing);

    await press(tester, find.text('All gaps'));
    await tester.tap(find.text('future reason').last);
    await tester.pumpAndSettle();
    expect(find.text('1 matching row'), findsOneWidget);
    expect(find.text('workstation-11'), findsOneWidget);
    await tester.enterText(find.byType(TextField), 'workstation-5');
    await tester.pumpAndSettle();
    expect(find.text('No rows match these filters.'), findsOneWidget);
    await press(tester, find.byTooltip('Clear filters'));
    expect(find.text('Showing 1–10 of 11'), findsOneWidget);

    for (final query in [' cve-2026-23456 ', 'BROWSER', 'example-11']) {
      await tester.enterText(find.byType(TextField), query);
      await tester.pumpAndSettle();
      expect(find.text('workstation-11'), findsOneWidget);
      expect(find.text('1 matching row'), findsOneWidget);
    }
    expect(repository.reads, 1);
    await press(tester, find.byType(CloseButton));
  });

  testWidgets('a searched candidate stays visible in a long, expandable list', (tester) async {
    final candidates = [for (var i = 1; i <= 8; i++) 'CVE-2026-1234$i'];
    repository.respond = () async => _review([_managed(1, held: true, candidates: candidates)]);
    await open(tester);
    await tester.pumpAndSettle();
    expect(find.textContaining('CVE-2026-12341 and 7 more'), findsOneWidget);
    await tester.enterText(find.byType(TextField), 'cve-2026-12348');
    await tester.pumpAndSettle();
    await press(tester, find.textContaining('CVE-2026-12348 and 7 more'));
    expect(find.textContaining('CVE-2026-12341, CVE-2026-12342'), findsOneWidget);
    expect(repository.reads, 1);
    await press(tester, find.byType(CloseButton));
  });

  testWidgets('expiry removes managed evidence without discarding a current register check', (tester) async {
    repository.respond = () async => _review([_managed(1, held: true), _registerOnly]);
    await open(tester);
    await tester.pumpAndSettle();
    expect(find.textContaining('CVE-2026-12345'), findsOneWidget);
    await tester.pump(const Duration(minutes: 16));
    await tester.pumpAndSettle();
    expect(find.textContaining('CVE-2026-12345'), findsNothing);
    expect(find.text('Device report'), findsNothing);
    expect(find.text('Waiting for a current KEV assessment.'), findsOneWidget);
    await press(tester, find.text('Register only (1)'));
    expect(find.text('REGISTER-01'), findsOneWidget);
    expect(repository.reads, 1);
    await press(tester, find.byType(CloseButton));
  });

  testWidgets('narrow review scrolls to host and mapping links and keeps register entries separate', (tester) async {
    repository.respond = () async => _review([_managed(1, held: true), _registerOnly]);
    await open(tester, size: const Size(360, 520));
    await tester.pumpAndSettle();
    expect(tester.takeException(), isNull);
    expect(find.textContaining('do not confirm current KEV exposure or authorise a patch'), findsOneWidget);
    expect(find.textContaining('1 previous detection held for verification'), findsOneWidget);
    expect(find.textContaining('Candidate CVEs · CVE-2026-12345, CVE-2026-23456'), findsOneWidget);
    expect(find.textContaining('Product examples · Example browser'), findsOneWidget);
    expect(find.textContaining('Last seen'), findsOneWidget);
    expect(find.textContaining('Agent 1.2.3'), findsOneWidget);
    expect(find.text('REGISTER-01'), findsNothing);

    await press(tester, find.text('Device report'));
    await press(tester, find.text('CVE Mapping'));
    expect(navigator.opened, [Routes.deviceReport('host-1'), Routes.vulnerabilitiesMapping]);
    await press(tester, find.text('Register only (1)'));
    expect(find.textContaining('outside the managed fleet'), findsOneWidget);
    expect(find.text('REGISTER-01'), findsOneWidget);
    expect(find.text('workstation-1'), findsNothing);
    expect(find.text('CVE Mapping'), findsNothing);
    expect(find.text('Device report'), findsNothing);
    expect(find.textContaining('Candidate CVEs ·'), findsNothing);
    await press(tester, find.text('Search Hosts'));
    expect(navigator.opened.last, Routes.hostsSearch('REGISTER-01'));
    expect(repository.reads, 1);
    expect(tester.takeException(), isNull);
    await press(tester, find.byType(CloseButton));
    await tester.pump(const Duration(minutes: 16));
    expect(tester.takeException(), isNull);
  });
}
