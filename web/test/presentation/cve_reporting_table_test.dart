import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:intl/intl.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/theme/kintsugi_palette.dart';
import 'package:kintsugi_web/core/widgets/buttons.dart';
import 'package:kintsugi_web/domain/entities/autonomy.dart';
import 'package:kintsugi_web/domain/entities/cve_remediation.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/cve_impact.dart';
import 'package:kintsugi_web/domain/entities/kev_coverage.dart';
import 'package:kintsugi_web/domain/entities/kev_coverage_gaps.dart';
import 'package:kintsugi_web/domain/entities/vulnerability.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/autonomy_usecases.dart';
import 'package:kintsugi_web/domain/usecases/vulnerability_usecases.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/cve_reporting_screen.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/recent_cves_panel.dart';

import '../support/kev_coverage.dart';

class _CoverageGaps implements KevCoverageGapsRepository {
  int reads = 0;

  @override
  Future<KevCoverageGaps> read() async {
    reads++;
    return const KevCoverageGaps(
      available: false,
      registerCurrent: false,
      syncedAtUtc: null,
      validUntilUtc: null,
      items: [],
    );
  }
}

class _DeviceRanking extends Fake implements AutonomyRepository {
  int reads = 0;

  @override
  Future<MostExposedDevices> mostExposedDevices({int take = 5}) async {
    expect(take, 500);
    reads++;
    if (reads == 2) throw const ApiException('Rechecking');
    return MostExposedDevices(
      devices: reads == 1 ? const [ExposedDevice(hostId: 'h1', hostname: 'workstation', exploitedCveCount: 2)] : const [],
      totalDevices: reads == 1 ? 1 : 0,
      validUntilUtc: DateTime.now().toUtc().add(const Duration(seconds: 10)),
    );
  }
}

/// The CVE Reporting table's headers and its page.
///
/// The property under test is almost always *what was asked of the server*, not what the widget
/// did with what it had. Filtering and sorting run on the server because the page is cut after
/// them: order a page in the browser and "the least-installed of the hundred highest-scoring"
/// reads as the fleet's least-installed. So these assert the outgoing [VulnerabilityQuery], and
/// the three things easiest to get wrong about it — that a filter or a sort goes back to page
/// one, that keystrokes collapse into one request, and that the two totals on screen are not
/// interchangeable.
void main() {
  late _FakeVulnerabilityRepository repository;

  setUp(() {
    repository = _FakeVulnerabilityRepository();
    locator
      ..registerSingleton(GetVulnerabilityOverview(repository))
      ..registerSingleton(MarkCveNotAffected(repository))
      ..registerSingleton(RemoveCveNotAffected(repository))
      ..registerSingleton(GetCveRemediation(_FakeRemediationRepository()))
      ..registerSingleton(PatchCveNow(_FakeRemediationRepository()));
  });

  tearDown(() => locator.reset());

  Future<void> pumpScreen(WidgetTester tester, {double width = 1600}) async {
    tester.view.physicalSize = Size(width, 2000);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);

    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: const Scaffold(body: CveReportingScreen()),
    ));
    await tester.pumpAndSettle();
  }

  testWidgets('draws its header controls at the width it declares as its floor', (tester) async {
    // 1180 is what a narrow display gets; the tests above all pump at 1600. A dropdown or a
    // search box wider than its column does not shrink, it overflows — which throws here and is
    // invisible in a release build.
    repository.findings = [_finding('CVE-2024-0001')];

    await pumpScreen(tester, width: 1420);

    expect(tester.takeException(), isNull);
    expect(find.text('PLATFORM'), findsOneWidget);
    expect(find.text('SCORE'), findsOneWidget);
    expect(find.text('DETAILS'), findsOneWidget);
  });

  testWidgets('Recently listed is its own tab, and leaves it when another is chosen', (tester) async {
    repository.findings = [_finding('CVE-2024-0001')];
    locator.registerSingleton(GetCveImpactList(repository));
    await pumpScreen(tester);
    expect(find.byType(RecentCvesPanel), findsNothing);

    await tester.tap(find.text('Recently listed'));
    await tester.pumpAndSettle();
    expect(find.byType(RecentCvesPanel), findsOneWidget);
    expect(find.text('CVE-2024-0001'), findsNothing, reason: 'the findings table is not under this tab');

    await tester.tap(find.textContaining('All matched CVEs'));
    await tester.pumpAndSettle();
    expect(find.byType(RecentCvesPanel), findsNothing);
    expect(find.text('CVE-2024-0001'), findsOneWidget);
  });

  testWidgets('the summary opens coverage gaps on demand even when KEV results are unavailable', (tester) async {
    final gaps = _CoverageGaps();
    locator.registerSingleton(GetKevCoverageGaps(gaps));
    repository.kevAvailable = false;
    await pumpScreen(tester);
    expect(gaps.reads, 0);
    final queries = repository.queries.length;
    await tester.tap(find.text('Review coverage gaps'));
    await tester.pumpAndSettle();
    expect(find.text('KEV coverage review'), findsOneWidget);
    expect(find.textContaining('Enrolment has not been assessed'), findsOneWidget);
    expect(gaps.reads, 1);
    await tester.tap(find.byType(CloseButton));
    await tester.pumpAndSettle();
    expect(repository.queries, hasLength(queries));
  });

  testWidgets('Devices affected drops an expired ranking and waits for a verified zero', (tester) async {
    final ranking = _DeviceRanking();
    locator.registerSingleton(GetMostExposedDevices(ranking));
    await pumpScreen(tester);
    await tester.tap(find.text('Devices affected (1 detected)'));
    await tester.pumpAndSettle();
    expect(find.text('workstation'), findsOneWidget);
    await tester.pump(const Duration(seconds: 11));
    await tester.pump();
    expect(find.text('workstation'), findsNothing);
    expect(find.text('Waiting for a current Kintsugi KEV assessment.'), findsOneWidget);
    expect(find.text('Devices affected (0 detected)'), findsNothing);
    await tester.pump(const Duration(minutes: 1));
    await tester.pump();
    expect(find.text('Devices affected (0 detected)'), findsOneWidget);
    expect(find.text('No open KEVs detected. KEV coverage unknown.'), findsOneWidget);
    await tester.pumpWidget(const SizedBox());
    await tester.pump(const Duration(minutes: 1));
    expect(ranking.reads, 3);
  });

  group('not affected', () {
    // The case that prompted it: NVD matched a 2011 Flash Player CVE to every Acrobat version, so
    // the fleet's only known-exploited finding could never be patched away.
    testWidgets('is offered once per product, never for a package, and sends the reason', (tester) async {
      repository.findings = [
        _finding('CVE-2011-0609', subjects: const [
          AffectedSubject(
            cpeMappingId: 'm1',
            subjectKind: VulnerabilitySubjectKind.application,
            displayName: 'Adobe Acrobat (64-bit)',
            version: '26.003.22210',
            hostCount: 517,
          ),
          AffectedSubject(
            cpeMappingId: 'm1',
            subjectKind: VulnerabilitySubjectKind.application,
            displayName: 'Adobe Acrobat (64-bit)',
            version: '26.003.22182',
            hostCount: 4,
          ),
          AffectedSubject(
            cpeMappingId: '',
            subjectKind: VulnerabilitySubjectKind.operatingSystemPackage,
            displayName: 'openssl',
            version: '3.0.11-1',
            hostCount: 1,
          ),
        ]),
      ];

      await pumpScreen(tester);
      await tester.tap(find.byTooltip('CVE detail'));
      await tester.pumpAndSettle();
      expect(find.text('Not Affected…'), findsOneWidget);

      await tester.ensureVisible(find.text('Not Affected…'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('Not Affected…'));
      await tester.pumpAndSettle();
      // Nothing is sent without a reason.
      await tester.tap(find.text('Mark Not Affected'));
      await tester.pumpAndSettle();
      expect(repository.marked, isEmpty);

      await tester.enterText(find.byType(TextField).last, ' NVD limits it to Acrobat 9 and 10 ');
      await tester.pump();
      final asked = repository.queries.length;
      await tester.tap(find.text('Mark Not Affected'));
      await tester.pumpAndSettle();

      expect(repository.marked, [('m1', 'CVE-2011-0609', 'NVD limits it to Acrobat 9 and 10')]);
      // The decision removes findings, so the list is asked for again.
      expect(repository.queries.length, asked + 1);
    });

    testWidgets('lists the decisions in force, and Undo withdraws one', (tester) async {
      repository.notAffected = const [
        CveNotAffected(
          id: 'd1',
          cpeMappingId: 'm1',
          displayName: 'Adobe Acrobat (64-bit)',
          cveId: 'CVE-2011-0609',
          reason: 'Flash Player bug',
          decidedBy: 'admin@example.com',
          decidedUtc: null,
        ),
      ];

      await pumpScreen(tester);
      expect(find.text('CVE-2011-0609 · Adobe Acrobat (64-bit)'), findsOneWidget);
      expect(find.textContaining('Needs review.'), findsOneWidget);

      await tester.tap(find.text('Undo'));
      await tester.pumpAndSettle();

      expect(repository.removed, ['d1']);
    });
  });

  group('the detail panel', () {
    testWidgets('stays shut until the row is expanded', (tester) async {
      // A hundred rows each carrying an advisory, a vector and a per-subject breakdown is not a
      // page anybody reads.
      repository.findings = [_finding('CVE-2024-0001', description: 'A heap overflow.')];

      await pumpScreen(tester);
      expect(find.text('A heap overflow.'), findsNothing);
      expect(find.text('View on NVD'), findsNothing);

      await tester.tap(find.byTooltip('CVE detail'));
      await tester.pumpAndSettle();

      expect(find.text('A heap overflow.'), findsOneWidget);
      expect(find.text('View on NVD'), findsOneWidget);
      // The control says which way it will go next. Scoped to the button, because every dropdown
      // in the header row draws the same chevron.
      expect(
        find.descendant(of: find.byTooltip('CVE detail'), matching: find.byIcon(Icons.expand_less)),
        findsOneWidget,
      );

      await tester.tap(find.byTooltip('CVE detail'));
      await tester.pumpAndSettle();

      expect(find.text('A heap overflow.'), findsNothing);
    });

    testWidgets('opens one row at a time', (tester) async {
      repository.findings = [
        _finding('CVE-2024-0001', description: 'The first one.'),
        _finding('CVE-2024-0002', description: 'The second one.'),
      ];

      await pumpScreen(tester);
      await tester.tap(find.byTooltip('CVE detail').first);
      await tester.pumpAndSettle();
      expect(find.text('The first one.'), findsOneWidget);

      await tester.tap(find.byTooltip('CVE detail').last);
      await tester.pumpAndSettle();

      expect(find.text('The first one.'), findsNothing);
      expect(find.text('The second one.'), findsOneWidget);
    });

    testWidgets('closes when the rows under it are replaced', (tester) async {
      // Kept open across a sort, the panel would reappear the moment that CVE's row came back —
      // which reads as the table remembering the wrong thing.
      repository.findings = [_finding('CVE-2024-0001', description: 'A heap overflow.')];

      await pumpScreen(tester);
      await tester.tap(find.byTooltip('CVE detail'));
      await tester.pumpAndSettle();
      expect(find.text('A heap overflow.'), findsOneWidget);

      await tester.tap(find.text('SCORE'));
      await tester.pumpAndSettle();

      expect(find.text('A heap overflow.'), findsNothing);
    });
  });

  group('coverage', () {
    VulnerabilitySummary summaryWith({required int confirmed, required int unmapped, DateTime? kevRefreshed, int detected = 0}) =>
        VulnerabilitySummary(
          knownExploitedCount: detected,
          totalCveCount: 10,
          affectedApplicationCount: 1,
          affectedHostCount: 1,
          unmappedSubjectCount: unmapped,
          notApplicableSubjectCount: 0,
          confirmedSubjectCount: confirmed,
          unassessableHostCount: 0,
          assessedPackageCount: 0,
          assessmentsPending: 0,
          lastAssessedUtc: null,
          kevCatalogVersion: '2026.11.20',
          kevRefreshedUtc: kevRefreshed,
        );

    // The "Known exploited" number is the first stat on the page.
    Color? exploitedNumberColour(WidgetTester tester) => tester.widget<Text>(find.text('0').first).style?.color;

    testWidgets('an empty exploited view over a barely-assessed fleet does not claim it is clean',
        (tester) async {
      repository.summary = summaryWith(confirmed: 3, unmapped: 1203, kevRefreshed: DateTime.utc(2026, 11, 27));

      await pumpScreen(tester);

      expect(find.textContaining('only 3 of 1206 applications and operating systems'), findsOneWidget);
      expect(find.textContaining('does not mean the fleet is clean'), findsOneWidget);
      expect(find.text('Nothing installed on this fleet is in CISA’s exploited catalogue.'), findsNothing);
      expect(exploitedNumberColour(tester), KintsugiPalette.light.amber);
    });

    testWidgets('mostly mapped legacy titles do not certify a zero',
        (tester) async {
      repository.summary = summaryWith(confirmed: 900, unmapped: 100, kevRefreshed: DateTime.utc(2026, 11, 27));

      await pumpScreen(tester);

      expect(find.textContaining('only 900 of 1000 applications and operating systems'), findsOneWidget);
      expect(find.text('Nothing installed on this fleet is in CISA’s exploited catalogue.'), findsNothing);
      expect(exploitedNumberColour(tester), KintsugiPalette.light.amber);
    });

    testWidgets('legacy coverage remains unknown when exactly half the titles are mapped', (tester) async {
      repository.summary = summaryWith(confirmed: 50, unmapped: 50, kevRefreshed: DateTime.utc(2026, 11, 27));

      await pumpScreen(tester);

      expect(exploitedNumberColour(tester), KintsugiPalette.light.amber);
      expect(find.textContaining('only 50 of 100'), findsOneWidget);
    });

    testWidgets('mapping every title on a legacy server still leaves device coverage unknown', (tester) async {
      repository.summary = summaryWith(confirmed: 1000, unmapped: 0, kevRefreshed: DateTime.utc(2026, 11, 27));

      await pumpScreen(tester);

      expect(find.text('No open KEVs detected. KEV coverage unknown.'), findsOneWidget);
      expect(exploitedNumberColour(tester), KintsugiPalette.light.amber);
    });

    testWidgets('only a certified complete zero is green', (tester) async {
      repository.summary = summaryWith(confirmed: 1000, unmapped: 0, kevRefreshed: DateTime.utc(2026, 11, 27));
      repository.coverage = completeCoverage;
      await pumpScreen(tester);
      expect(find.textContaining('Complete KEV coverage'), findsOneWidget);
      expect(find.text('No open KEVs detected on assessed devices.'), findsOneWidget);
      expect(exploitedNumberColour(tester), KintsugiPalette.light.green);
    });

    testWidgets('partial KEV coverage and held detections stay visible at zero on a narrow screen', (tester) async {
      repository.summary = summaryWith(confirmed: 1000, unmapped: 0, kevRefreshed: DateTime.utc(2026, 11, 27));
      repository.coverage = partialCoverage;
      await pumpScreen(tester, width: 360);
      expect(tester.takeException(), isNull);
      expect(find.textContaining('44 of 48 managed devices had at least one check'), findsOneWidget);
      expect(find.textContaining('7 previous detections held'), findsOneWidget);
      expect(find.text('Known exploited (0 detected)'), findsOneWidget);
      expect(find.text('No open KEVs detected. Partial KEV coverage.'), findsOneWidget);
      expect(exploitedNumberColour(tester), KintsugiPalette.light.amber);
      expect(tester.widget<Text>(find.text('0').first).semanticsLabel, contains('Partial KEV coverage'));
    });

    testWidgets('partial coverage never hides a current positive or counts previous detections', (tester) async {
      repository.summary = summaryWith(confirmed: 1000, unmapped: 0, kevRefreshed: DateTime.utc(2026, 11, 27), detected: 2);
      repository.findings = [_finding('CVE-2024-0001'), _finding('CVE-2024-0002')];
      repository.coverage = partialCoverage;
      await pumpScreen(tester);
      expect(find.text('Known exploited (2 detected)'), findsOneWidget);
      expect(tester.widget<Text>(find.text('2').first).style?.color, KintsugiPalette.light.red);
      expect(find.textContaining('7 previous detections held'), findsOneWidget);
      expect(find.text('CVE-2024-0001'), findsOneWidget);
    });

    testWidgets('an unavailable ledger hides KEV totals, rows and device rankings but keeps the other tabs', (tester) async {
      repository.kevAvailable = false;
      repository.coverage = partialCoverage;
      repository.summary = summaryWith(confirmed: 1000, unmapped: 0, kevRefreshed: DateTime.utc(2026, 11, 27));
      repository.findings = [_finding('CVE-2024-0001')];
      locator.registerSingleton(GetMostExposedDevices(_DeviceRanking()));
      await pumpScreen(tester);
      expect(find.text('Known exploited (unavailable)'), findsOneWidget);
      expect(find.text('Known exploited (0 detected)'), findsNothing);
      expect(find.textContaining('KEV results unavailable'), findsOneWidget);
      expect(find.text('CVE-2024-0001'), findsNothing);
      expect(find.textContaining('7 previous detections held'), findsOneWidget);
      expect(find.text('Devices affected (1 detected)'), findsNothing);
      await tester.tap(find.text('Devices affected'));
      await tester.pumpAndSettle();
      expect(find.text('Waiting for a current Kintsugi KEV assessment.'), findsOneWidget);
      expect(find.text('workstation'), findsNothing);
      await tester.tap(find.textContaining('All matched CVEs'));
      await tester.pumpAndSettle();
      expect(find.text('CVE-2024-0001'), findsOneWidget);
      await tester.pumpWidget(const SizedBox());
    });

    testWidgets('nothing assessed shows the "not assessed yet" panel and an amber number', (tester) async {
      repository.summary = summaryWith(confirmed: 0, unmapped: 12, kevRefreshed: DateTime.utc(2026, 11, 27));

      await pumpScreen(tester);

      expect(find.textContaining('Nothing has been assessed yet'), findsOneWidget);
      expect(exploitedNumberColour(tester), KintsugiPalette.light.amber);
    });

    testWidgets('an empty legacy fleet shows the "not assessed yet" panel and an amber number', (tester) async {
      repository.summary = summaryWith(confirmed: 0, unmapped: 0, kevRefreshed: DateTime.utc(2026, 11, 27));

      await pumpScreen(tester);

      expect(find.textContaining('Nothing has been assessed yet'), findsOneWidget);
      expect(exploitedNumberColour(tester), KintsugiPalette.light.amber);
    });

    testWidgets('a catalogue that never loaded is not a clean result: amber number, and the empty row says so', (tester) async {
      repository.summary = summaryWith(confirmed: 1000, unmapped: 0);

      await pumpScreen(tester);

      expect(find.textContaining('has not been loaded yet'), findsOneWidget);
      expect(find.text('CISA’s catalogue hasn’t loaded yet, so nothing can be flagged as exploited.'), findsOneWidget);
      expect(find.text('Nothing installed on this fleet is in CISA’s exploited catalogue.'), findsNothing);
      expect(exploitedNumberColour(tester), KintsugiPalette.light.amber);
    });

    testWidgets('says which catalogue is loaded and when it was refreshed', (tester) async {
      repository.summary = summaryWith(confirmed: 900, unmapped: 100, kevRefreshed: DateTime.utc(2026, 11, 27, 13, 47));

      await pumpScreen(tester);

      expect(find.textContaining('has not been loaded yet'), findsNothing);
      // Shown in the viewer's own time zone, like every other timestamp in the UI.
      final day = DateFormat('yyyy-MM-dd').format(DateTime.utc(2026, 11, 27, 13, 47).toLocal());
      expect(find.textContaining('catalogue 2026.11.20, refreshed $day'), findsOneWidget);
    });
  });

  group('the Score column', () {
    testWidgets('carries the number and its provenance, leaving the band to Severity',
        (tester) async {
      repository.findings = [_finding('CVE-2024-0001', score: 9.8, derived: true)];

      await pumpScreen(tester);

      expect(find.text('HIGH'), findsOneWidget);
      expect(find.text('9.8'), findsOneWidget);
      expect(find.text('calculated'), findsOneWidget);
    });

    testWidgets('is blank when the finding cannot be ranked, and Severity says why',
        (tester) async {
      // Either half missing means unscored, which is also what the Severity filter's Unscored
      // option matches — the cells and the filter must not come to disagree about which rows
      // those are.
      repository.findings = [_finding('CVE-2024-0001', score: null, severity: null)];

      await pumpScreen(tester);

      expect(find.text('Unscored'), findsOneWidget);
      expect(find.text('0.0'), findsNothing);
    });

    testWidgets('sorts on its own key, not the Severity column\'s', (tester) async {
      // Two columns, two orders: a v2 HIGH and a v3 HIGH do not begin at the same figure.
      repository.findings = [_finding('CVE-2024-0001')];

      await pumpScreen(tester);
      await tester.tap(find.text('SCORE'));
      await tester.pumpAndSettle();

      expect(repository.lastQuery.sortKey, VulnerabilitySortKey.score);

      await tester.tap(find.text('SEVERITY'));
      await tester.pumpAndSettle();

      expect(repository.lastQuery.sortKey, VulnerabilitySortKey.severity);
    });

    testWidgets('filters by a floor rather than by a band', (tester) async {
      repository.findings = [_finding('CVE-2024-0001')];

      await pumpScreen(tester);
      await tester.tap(find.text('Any score'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('7 and above').last);
      await tester.pumpAndSettle();

      expect(repository.lastQuery.minScore, '7');
      expect(repository.lastQuery.page, 0);
      expect(repository.lastQuery.hasFilters, isTrue);
    });
  });

  group('the Platform column', () {
    testWidgets('shows every family a CVE reaches, not just the first', (tester) async {
      // One is the exception, not the rule: an OpenSSL flaw is a Homebrew install on the laptops
      // and a distribution package on the servers, and showing one would send somebody to patch
      // half the estate.
      repository.findings = [_finding('CVE-2024-0001', platforms: const ['Linux', 'macOS'])];

      await pumpScreen(tester);

      expect(find.text('LINUX'), findsOneWidget);
      expect(find.text('MACOS'), findsOneWidget);
    });

    testWidgets('shows Unknown as a platform rather than as a blank', (tester) async {
      // A host whose reported operating system nothing recognises is exposed just the same.
      repository.findings = [_finding('CVE-2024-0001', platforms: const ['Unknown'])];

      await pumpScreen(tester);

      expect(find.text('UNKNOWN'), findsOneWidget);
    });
  });

  group('the headers', () {
    testWidgets('sort on the server, descending first and reversing on a second press',
        (tester) async {
      repository.findings = [_finding('CVE-2024-0001')];

      await pumpScreen(tester);
      await tester.tap(find.text('SEVERITY'));
      await tester.pumpAndSettle();

      expect(repository.lastQuery.sortKey, VulnerabilitySortKey.severity);
      // Worst first is what anybody wants of a severity the first time they ask for it.
      expect(repository.lastQuery.sortAscending, isFalse);

      await tester.tap(find.text('SEVERITY'));
      await tester.pumpAndSettle();

      expect(repository.lastQuery.sortAscending, isTrue);
    });

    testWidgets('go back to page one when the order changes', (tester) async {
      // The row that was on page seven of the old order is not on page seven of the new one.
      repository.total = 250;
      repository.findings = [_finding('CVE-2024-0001')];

      await pumpScreen(tester);
      await tester.tap(find.text('Next'));
      await tester.pumpAndSettle();
      expect(repository.lastQuery.page, 1);

      await tester.tap(find.text('INSTALLS'));
      await tester.pumpAndSettle();

      expect(repository.lastQuery.sortKey, VulnerabilitySortKey.installs);
      expect(repository.lastQuery.page, 0);
    });

    testWidgets('filter on the server and go back to page one', (tester) async {
      repository.total = 250;
      repository.findings = [_finding('CVE-2024-0001')];

      await pumpScreen(tester);
      await tester.tap(find.text('Next'));
      await tester.pumpAndSettle();

      await tester.tap(find.text('Any platform'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('Windows').last);
      await tester.pumpAndSettle();

      expect(repository.lastQuery.platform, 'Windows');
      expect(repository.lastQuery.page, 0);
    });

    testWidgets('collapse a typed search into one request', (tester) async {
      // Each of these runs on the server, so an un-debounced field is a round trip per keystroke
      // — and the last answer back is not necessarily the last one sent.
      repository.findings = [_finding('CVE-2024-0001')];

      await pumpScreen(tester);
      final before = repository.queries.length;

      await tester.enterText(find.byType(TextField).at(1), 'CVE');
      await tester.enterText(find.byType(TextField).at(1), 'CVE-2024');
      await tester.enterText(find.byType(TextField).at(1), 'CVE-2024-0001');
      await tester.pump(const Duration(milliseconds: 100));

      expect(repository.queries.length, before, reason: 'still inside the debounce window');

      await tester.pumpAndSettle(const Duration(milliseconds: 500));

      expect(repository.queries.length, before + 1);
      expect(repository.lastQuery.cveSearch, 'CVE-2024-0001');
    });

    testWidgets('do not drop one search because the other was typed in next', (tester) async {
      // With a single shared timer, moving between the two boxes inside the debounce window
      // cancelled the first field's pending request, and the second field's event carried no
      // value for it — so the text still visible in the first box was never applied.
      repository.findings = [_finding('CVE-2024-0001')];

      await pumpScreen(tester);
      final fields = find.byType(TextField);

      await tester.enterText(fields.at(1), 'CVE-2021');
      await tester.pump(const Duration(milliseconds: 100));
      await tester.enterText(fields.last, 'openssl');
      await tester.pumpAndSettle(const Duration(milliseconds: 500));

      expect(repository.lastQuery.cveSearch, 'CVE-2021');
      expect(repository.lastQuery.subjectSearch, 'openssl');
    });
  });

  group('the page', () {
    testWidgets('counts the matching findings, not the fleet total', (tester) async {
      // The two numbers measure different things and will disagree the moment a filter is on, so
      // one of them says "matching" and the other does not.
      repository.total = 5;
      repository.pageSize = 2;
      repository.findings = [_finding('CVE-2024-0001'), _finding('CVE-2024-0002')];

      await pumpScreen(tester);

      expect(find.text('Showing 1–2 of 5 matching'), findsOneWidget);
      expect(find.text('Page 1 of 3'), findsOneWidget);
    });

    testWidgets('is not offered at all when everything fits on one', (tester) async {
      repository.total = 2;
      repository.findings = [_finding('CVE-2024-0001'), _finding('CVE-2024-0002')];

      await pumpScreen(tester);

      expect(find.text('Next'), findsNothing);
    });

    testWidgets('takes the page the server actually returned', (tester) async {
      // The server clamps past the end, so a filter that shrinks the set under the reader lands
      // them on the last page rather than on an empty table.
      repository.total = 250;
      repository.clampTo = 0;
      repository.findings = [_finding('CVE-2024-0001')];

      await pumpScreen(tester);
      await tester.tap(find.text('Next'));
      await tester.pumpAndSettle();

      expect(find.text('Page 1 of 3'), findsOneWidget);
    });
  });

  group('clearing', () {
    testWidgets('is offered only once something is filtering, and resets all of it',
        (tester) async {
      repository.findings = [_finding('CVE-2024-0001')];

      await pumpScreen(tester);
      expect(find.widgetWithText(SecondaryButton, 'Clear Filters'), findsNothing);

      await tester.tap(find.text('Any severity'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('CRITICAL').last);
      await tester.pumpAndSettle();

      expect(find.widgetWithText(SecondaryButton, 'Clear Filters'), findsOneWidget);

      await tester.tap(find.widgetWithText(SecondaryButton, 'Clear Filters'));
      await tester.pumpAndSettle();

      expect(repository.lastQuery.severity, VulnerabilityQuery.anyValue);
      expect(repository.lastQuery.hasFilters, isFalse);
    });

    testWidgets('is still on screen when the filters have emptied the table', (tester) async {
      // The defect this is here for: the empty state replaced the whole table, and the toolbar
      // holding Clear Filters went with it — so the message saying "clear them from the toolbar
      // above" pointed at a control that was no longer drawn, and reloading the page was the
      // only way back.
      repository.findings = [_finding('CVE-2024-0001')];

      await pumpScreen(tester);
      repository.findings = [];
      repository.total = 0;

      await tester.tap(find.text('Any platform'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('Windows').last);
      await tester.pumpAndSettle();

      expect(find.textContaining('No CVE matches these filters'), findsOneWidget);
      expect(find.widgetWithText(SecondaryButton, 'Clear Filters'), findsOneWidget);
      // Under Affects, the wide column — not crammed into the 190px CVE column, which is where a
      // short cell list lands by default.
      expect(
        tester.getRect(find.textContaining('No CVE matches these filters')).left,
        greaterThan(tester.getRect(find.text('AFFECTS')).left - 1),
      );

      repository.findings = [_finding('CVE-2024-0001')];
      repository.total = 1;
      await tester.tap(find.widgetWithText(SecondaryButton, 'Clear Filters'));
      await tester.pumpAndSettle();

      expect(find.text('CVE-2024-0001'), findsOneWidget);
    });

    testWidgets('empties the search boxes as well as the query', (tester) async {
      // SearchField seeds its controller once, so clearing the filters used to leave the typed
      // text sitting in the box claiming a filter that was no longer applied.
      repository.findings = [_finding('CVE-2024-0001')];

      await pumpScreen(tester);
      await tester.enterText(find.byType(TextField).at(1), 'CVE-2021');
      await tester.pumpAndSettle(const Duration(milliseconds: 500));
      expect(repository.lastQuery.cveSearch, 'CVE-2021');

      await tester.tap(find.widgetWithText(SecondaryButton, 'Clear Filters'));
      await tester.pumpAndSettle();

      expect(repository.lastQuery.cveSearch, isEmpty);
      expect(find.text('CVE-2021'), findsNothing);
    });
  });
}

VulnerabilityFinding _finding(
  String cveId, {
  List<String> platforms = const ['macOS'],
  double? score = 7.5,
  String? severity = 'HIGH',
  bool derived = false,
  String? description,
  List<AffectedSubject>? subjects,
}) =>
    VulnerabilityFinding(
      cveId: cveId,
      description: description,
      cvssBaseScore: score,
      cvssSeverity: severity,
      cvssVector: null,
      cvssVersion: '3.1',
      cvssDerivedFromVector: derived,
      publishedUtc: null,
      knownExploited: false,
      kevDateAddedUtc: null,
      kevDueDateUtc: null,
      kevKnownRansomwareUse: false,
      kevShortDescription: null,
      kevRequiredAction: null,
      hostCount: 3,
      affectedSubjects: subjects ?? const [
        AffectedSubject(
          cpeMappingId: '',
          subjectKind: VulnerabilitySubjectKind.application,
          displayName: 'openssl',
          version: '3.0.11',
          hostCount: 3,
        ),
      ],
      platforms: platforms,
    );

/// The remediation panel under an expanded row asks for this; nothing here is about it (see cve_remediation_test.dart), so it
/// answers a CVE with nothing affected and nothing to contain.
class _FakeRemediationRepository implements CveRemediationRepository {
  @override
  Future<CveRemediation> read(String cveId) async => CveRemediation(
        cveId: cveId,
        automaticallyForced: false,
        forcedFromUtc: null,
        subjects: const [],
        patchNowHostCount: 0,
        needsContainment: false,
        steps: const [],
        references: const [],
        draft: null,
        draftExpected: false,
      );

  @override
  Future<int> patchNow(String cveId) async => 0;
}

/// Answers whatever it is told to, and records what it was asked. It deliberately does **not**
/// filter or sort: the point of every assertion here is the outgoing query, because that is where
/// the behaviour lives now.
class _FakeVulnerabilityRepository implements VulnerabilityRepository {
  @override
  Future<CveImpact> readImpact(String cveId) => throw UnimplementedError();

  @override
  Future<List<CveImpactListItem>> readImpactList() async => const [];

  List<VulnerabilityFinding> findings = const [];
  int total = 1;
  int pageSize = 100;

  /// A page the server would clamp the request to, as it does past the end of a shrunken set.
  int? clampTo;

  /// What the header says. Tests that care about coverage replace it.
  KevCoverage? coverage;
  bool kevAvailable = true;
  VulnerabilitySummary summary = const VulnerabilitySummary(
    knownExploitedCount: 0,
    totalCveCount: 847,
    affectedApplicationCount: 1,
    affectedHostCount: 1,
    unmappedSubjectCount: 0,
    notApplicableSubjectCount: 0,
    confirmedSubjectCount: 1,
    unassessableHostCount: 0,
    assessedPackageCount: 0,
    assessmentsPending: 0,
    lastAssessedUtc: null,
    kevCatalogVersion: '2026.11.20',
    kevRefreshedUtc: null,
  );

  final List<VulnerabilityQuery> queries = [];

  VulnerabilityQuery get lastQuery => queries.last;

  @override
  Future<VulnerabilityOverview> readOverview(VulnerabilityQuery query) async {
    queries.add(query);
    return VulnerabilityOverview(
      summary: summary,
      coverage: coverage,
      kevAvailable: kevAvailable,
      findings: findings,
      page: clampTo ?? query.page,
      pageSize: pageSize,
      filteredCount: total,
      notAffected: notAffected,
    );
  }

  List<CveNotAffected> notAffected = const [];
  final List<(String, String, String)> marked = [];
  final List<String> removed = [];

  @override
  Future<void> markCveNotAffected({required String cpeMappingId, required String cveId, required String reason}) async =>
      marked.add((cpeMappingId, cveId, reason));

  @override
  Future<void> removeCveNotAffected(String id) async => removed.add(id);

  @override
  Future<List<CpeMapping>> readMappings() => throw UnimplementedError();

  @override
  Future<List<CpeCandidate>> searchCpeDictionary(String keyword) => throw UnimplementedError();

  @override
  Future<void> confirmMapping({required String id, required String vendor, required String product}) =>
      throw UnimplementedError();

  @override
  Future<BulkMappingResult> confirmMappings(List<String> ids) => throw UnimplementedError();

  @override
  Future<BulkMappingResult> resetMappings(List<String> ids) => throw UnimplementedError();

  @override
  Future<BulkMappingResult> markMappingsNotApplicable(List<String> ids) => throw UnimplementedError();

  @override
  Future<void> markMappingNotApplicable({required String id, String? notes}) =>
      throw UnimplementedError();

  @override
  Future<void> resetMapping(String id) => throw UnimplementedError();

  @override
  Future<VulnerabilityRunStatus> readRunStatus() => throw UnimplementedError();

  @override
  Future<VulnerabilityRunStatus> startRun() => throw UnimplementedError();

  @override
  Future<VulnerabilityRunStatus> cancelRun() => throw UnimplementedError();
}
