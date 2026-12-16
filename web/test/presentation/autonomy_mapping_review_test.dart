import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:kintsugi_web/core/router/app_router.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/vulnerability.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_mapping_review.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/vulnerabilities_bloc.dart';

CpeMapping _m(
  String name,
  CpeMappingStatus status,
  int hosts, {
  int exploited = 0,
  int? cisa,
}) => CpeMapping(
  id: name,
  subjectKind: CpeSubjectKind.application,
  subjectKey: name.toLowerCase(),
  displayName: name,
  vendor: 'v',
  product: 'p',
  status: status,
  suggestionSource: CpeSuggestionSource.ai,
  suggestionNotes: null,
  confirmedAtUtc: null,
  hostCount: hosts,
  versions: const [],
  matchCount: 0,
  knownExploitedCount: exploited,
  lastAssessedUtc: null,
  lastError: null,
  unassessableReason: null,
  confidence: CpeConfidence.none,
  confidenceReason: null,
  cisaListedCount: cisa,
);

void main() {
  final rows = [
    _m('Small', CpeMappingStatus.suggested, 3),
    _m('Big', CpeMappingStatus.suggested, 90),
    _m('Used', CpeMappingStatus.confirmed, 40, exploited: 2),
    _m('Quiet', CpeMappingStatus.confirmed, 70),
    _m('Skipped', CpeMappingStatus.notApplicable, 99, exploited: 5),
  ];

  test(
    'counts only awaiting rows and confirmed rows with an exploited CVE',
    () {
      final r = MappingReview.from(rows);
      expect((r.awaiting, r.awaitingDevices), (2, 93));
      expect((r.exploited, r.exploitedDevices), (1, 40));
    },
  );

  test('lists exploited rows first, then awaiting ones, each by devices', () {
    expect(MappingReview.from(rows).top.map((m) => m.displayName), [
      'Used',
      'Big',
      'Small',
    ]);
  });

  test(
    'a link sets the filters, and an unknown value leaves the whole queue',
    () {
      final f = CpeMappingFilters.fromQuery({
        'status': 'confirmed',
        'cves': 'exploited',
      });
      expect((f.status, f.cves), ('confirmed', 'exploited'));
      final bad = CpeMappingFilters.fromQuery({'status': 'nope', 'cves': 'x'});
      expect((bad.status, bad.cves), ('all', 'all'));
      expect(
        Routes.vulnerabilitiesMappingFor(status: 'suggested'),
        '/vulnerabilities/mapping?status=suggested',
      );
    },
  );

  test('the circle puts one ring up to eight logos and two rings above that, all inside the box', () {
    expect(ringPositions(0), isEmpty);
    expect(ringPositions(5), hasLength(5));
    expect(ringPositions(14), hasLength(14));
    for (final o in ringPositions(14)) {
      expect(o.dx, inInclusiveRange(0.05, 0.95));
      expect(o.dy, inInclusiveRange(0.05, 0.95));
    }
  });

  Future<GoRouter> pumpCard(
    WidgetTester tester, {
    List<CpeMapping>? approved,
    List<CpeMapping>? only,
  }) async {
    final router = GoRouter(
      routes: [
        GoRoute(
          path: '/',
          builder: (_, _) => Scaffold(
            body: SingleChildScrollView(
              child: MappingReviewCard(
                review: MappingReview.from(only ?? rows),
                onApprove: (m) async => approved?.add(m),
                onNotApplicable: (m) async {},
              ),
            ),
          ),
        ),
        GoRoute(
          path: Routes.vulnerabilitiesMapping,
          builder: (_, _) => const SizedBox(),
        ),
      ],
    );
    await tester.pumpWidget(
      MaterialApp.router(theme: AppTheme.light(), routerConfig: router),
    );
    return router;
  }

  testWidgets(
    'shows a round logo for each mapping and the total in the middle',
    (tester) async {
      await pumpCard(tester);
      expect(find.text('3'), findsOneWidget);
      expect(find.byKey(const Key('mapping-bubble-Big')), findsOneWidget);
      expect(find.byKey(const Key('mapping-bubble-Skipped')), findsNothing);
    },
  );

  testWidgets(
    'a tap on a logo opens the card, and Approve sends that mapping',
    (tester) async {
      final approved = <CpeMapping>[];
      await pumpCard(tester, approved: approved);
      await tester.tap(find.byKey(const Key('mapping-bubble-Big')));
      await tester.pumpAndSettle();
      expect(find.byKey(const Key('mapping-hover-card')), findsOneWidget);
      expect(find.text('Matched to  v:p'), findsOneWidget);
      await tester.tap(find.text('Approve'));
      await tester.pumpAndSettle();
      expect(approved.map((m) => m.id), ['Big']);
      expect(find.byKey(const Key('mapping-hover-card')), findsNothing);
    },
  );

  testWidgets(
    'a confirmed mapping offers no Approve, only the way to CVE Mapping',
    (tester) async {
      await pumpCard(tester);
      await tester.tap(find.byKey(const Key('mapping-bubble-Used')));
      await tester.pumpAndSettle();
      expect(find.text('Approve'), findsNothing);
      expect(find.text('Open in CVE Mapping'), findsOneWidget);
    },
  );

  testWidgets('the buttons open CVE Mapping already filtered', (tester) async {
    final opened = <String>[];
    final router = GoRouter(
      routes: [
        GoRoute(
          path: '/',
          builder: (_, _) => Scaffold(
            body: SingleChildScrollView(
              child: MappingReviewCard(review: MappingReview.from(rows)),
            ),
          ),
        ),
        GoRoute(
          path: Routes.vulnerabilitiesMapping,
          builder: (_, state) {
            opened.add(state.uri.toString());
            return const SizedBox();
          },
        ),
      ],
    );
    await tester.pumpWidget(
      MaterialApp.router(theme: AppTheme.light(), routerConfig: router),
    );
    await tester.ensureVisible(find.text('Check 1 with exploited CVEs'));
    await tester.tap(find.text('Check 1 with exploited CVEs'));
    await tester.pumpAndSettle();
    expect(opened, [
      '/vulnerabilities/mapping?status=confirmed&cves=exploited',
    ]);
  });

  test('awaiting mappings CISA lists most exploited CVEs for come first', () {
    final review = MappingReview.from([
      _m('Many devices', CpeMappingStatus.suggested, 50, cisa: 0),
      _m('Few devices', CpeMappingStatus.suggested, 2, cisa: 7),
      _m('Unknown', CpeMappingStatus.suggested, 9),
    ]);
    expect(review.top.map((m) => m.id), ['Few devices', 'Many devices', 'Unknown']);
  });

  testWidgets('the card says what CISA lists for an awaiting mapping', (
    tester,
  ) async {
    await pumpCard(
      tester,
      only: [_m('Seven', CpeMappingStatus.suggested, 2, cisa: 7)],
    );
    await tester.tap(find.byKey(const Key('mapping-bubble-Seven')));
    await tester.pumpAndSettle();
    expect(
      find.textContaining('CISA lists 7 exploited CVEs'),
      findsOneWidget,
    );
  });
}
