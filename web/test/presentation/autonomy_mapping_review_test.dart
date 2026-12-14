import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:kintsugi_web/core/router/app_router.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/vulnerability.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_mapping_review.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/vulnerabilities_bloc.dart';

CpeMapping _m(String name, CpeMappingStatus status, int hosts, {int exploited = 0}) => CpeMapping(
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
    );

void main() {
  final rows = [
    _m('Small', CpeMappingStatus.suggested, 3),
    _m('Big', CpeMappingStatus.suggested, 90),
    _m('Used', CpeMappingStatus.confirmed, 40, exploited: 2),
    _m('Quiet', CpeMappingStatus.confirmed, 70),
    _m('Skipped', CpeMappingStatus.notApplicable, 99, exploited: 5),
  ];

  test('counts only awaiting rows and confirmed rows with an exploited CVE', () {
    final r = MappingReview.from(rows);
    expect((r.awaiting, r.awaitingDevices), (2, 93));
    expect((r.exploited, r.exploitedDevices), (1, 40));
  });

  test('lists exploited rows first, then awaiting ones, each by devices', () {
    expect(MappingReview.from(rows).top.map((m) => m.displayName), ['Used', 'Big', 'Small']);
  });

  test('a link sets the filters, and an unknown value leaves the whole queue', () {
    final f = CpeMappingFilters.fromQuery({'status': 'confirmed', 'cves': 'exploited'});
    expect((f.status, f.cves), ('confirmed', 'exploited'));
    final bad = CpeMappingFilters.fromQuery({'status': 'nope', 'cves': 'x'});
    expect((bad.status, bad.cves), ('all', 'all'));
    expect(Routes.vulnerabilitiesMappingFor(status: 'suggested'), '/vulnerabilities/mapping?status=suggested');
  });

  testWidgets('the buttons open CVE Mapping already filtered', (tester) async {
    final opened = <String>[];
    final router = GoRouter(routes: [
      GoRoute(path: '/', builder: (_, _) => Scaffold(body: MappingReviewCard(review: MappingReview.from(rows)))),
      GoRoute(path: Routes.vulnerabilitiesMapping, builder: (_, state) {
        opened.add(state.uri.toString());
        return const SizedBox();
      }),
    ]);
    await tester.pumpWidget(MaterialApp.router(theme: AppTheme.light(), routerConfig: router));
    expect(find.text('2 awaiting review, on 93 devices (device counts overlap)'), findsOneWidget);
    await tester.tap(find.text('Check 1 with exploited CVEs'));
    await tester.pumpAndSettle();
    expect(opened, ['/vulnerabilities/mapping?status=confirmed&cves=exploited']);
  });
}
