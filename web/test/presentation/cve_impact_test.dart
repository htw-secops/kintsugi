import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/data/models/cve_impact_mapper.dart';
import 'package:kintsugi_web/domain/entities/cve_impact.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/vulnerability_usecases.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/cve_impact_card.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/recent_cves_panel.dart';

Map<String, dynamic> _json({
  String basis = 'assumed',
  bool impacted = true,
}) => {
  'cveId': 'CVE-2026-142748',
  'impacted': impacted,
  'basis': basis,
  'headline': impacted
      ? 'Impact unknown. Kintsugi cannot rule out an affected device.'
      : 'Not impacted. Checked.',
  'reasons': impacted ? ['Kintsugi does not track Microsoft IIS.'] : <String>[],
  'evidence': [
    {'source': 'Product', 'result': 'not_visible', 'detail': 'Not tracked.'},
    {'source': 'CrowdStrike', 'result': 'clear', 'detail': 'No open finding.'},
  ],
  'fixes': <Map<String, dynamic>>[],
  'requiredAction': 'Patch it.',
  'facts': {
    'cvssBaseScore': 9.8,
    'cvssSeverity': 'CRITICAL',
    'knownExploited': true,
    'vendor': 'Microsoft',
    'product': 'IIS',
  },
};

class _Repo extends Fake implements VulnerabilityRepository {
  _Repo(this.json);

  final Map<String, dynamic> json;
  String? asked;

  @override
  Future<List<CveImpactListItem>> readImpactList() async =>
      cveImpactListFromJson({
        'items': [
          {
            'cveId': 'CVE-2026-1',
            'impacted': true,
            'basis': 'confirmed',
            'reason': 'Found on this fleet (package).',
            'listedBy': ['CISA', 'VulnCheck'],
            'vendor': 'Acme',
            'product': 'Widget',
          },
          {
            'cveId': 'CVE-2026-2',
            'impacted': false,
            'basis': 'checked',
            'reason': 'Every affected product was checked.',
          },
          {
            'cveId': 'CVE-2026-3',
            'impacted': false,
            'basis': 'surprise',
            'reason': 'x',
          },
        ],
      });

  @override
  Future<CveImpact> readImpact(String cveId) async {
    asked = cveId;
    return cveImpactFromJson(json);
  }
}

void main() {
  group('cveImpactFromJson', () {
    test('reads the verdict, evidence and facts', () {
      final impact = cveImpactFromJson(_json());

      expect(impact.impacted, isTrue);
      expect(impact.basis, ImpactBasis.assumed);
      expect(impact.evidence.first.result, ImpactResult.notVisible);
      expect(impact.cvssScore, 9.8);
      expect(impact.knownExploited, isTrue);
    });

    test('a fix says whether a newer version is known, and anything else reads as unknown', () {
      final json = _json()
        ..['fixes'] = [
          {'name': 'A', 'version': '1', 'hostCount': 1, 'updateState': 'none'},
          {'name': 'B', 'version': '1', 'hostCount': 1, 'updateState': 'available'},
          {'name': 'C', 'version': '1', 'hostCount': 1, 'updateState': 'something new'},
          {'name': 'D', 'version': '1', 'hostCount': 1},
        ];

      expect(cveImpactFromJson(json).fixes.map((f) => f.updateState), [
        ImpactUpdateState.none,
        ImpactUpdateState.available,
        ImpactUpdateState.unknown,
        ImpactUpdateState.unknown,
      ]);
    });

    test('a no is only believed with the checked basis', () {
      // A newer server, or a bad reply, must never turn into a calmer answer than the server gave.
      expect(
        cveImpactFromJson(_json(basis: 'something-new', impacted: false))
            .impacted,
        isTrue,
      );
      expect(
        cveImpactFromJson(_json(basis: 'confirmed', impacted: false)).impacted,
        isTrue,
      );
      expect(
        cveImpactFromJson(_json(basis: 'checked', impacted: false)).impacted,
        isFalse,
      );
    });

    test('an empty reply reads as an assumed yes', () {
      final impact = cveImpactFromJson(<String, dynamic>{});

      expect(impact.impacted, isTrue);
      expect(impact.basis, ImpactBasis.assumed);
    });
  });

  group('CveImpactCard', () {
    setUp(() async {
      await locator.reset();
    });

    Future<_Repo> pump(WidgetTester tester, Map<String, dynamic> json) async {
      final repo = _Repo(json);
      locator.registerSingleton(GetCveImpact(repo));
      await tester.pumpWidget(
        const MaterialApp(
          home: Scaffold(body: SingleChildScrollView(child: CveImpactCard())),
        ),
      );
      return repo;
    }

    testWidgets('shows UNKNOWN for an unverified impact and explains it on click', (
      tester,
    ) async {
      final repo = await pump(tester, _json());

      await tester.enterText(find.byType(TextField), 'CVE-2026-142748');
      await tester.tap(find.text('Check'));
      await tester.pumpAndSettle();

      expect(repo.asked, 'CVE-2026-142748');
      expect(find.text('UNKNOWN'), findsOneWidget);
      expect(find.text('IMPACTED'), findsNothing);
      expect(find.text('INSUFFICIENT EVIDENCE'), findsOneWidget);
      expect(find.text('Why this answer'), findsNothing);

      await tester.tap(find.text('UNKNOWN'));
      await tester.pumpAndSettle();

      expect(find.text('Why this answer'), findsOneWidget);
      expect(
        find.textContaining('does not track Microsoft IIS'),
        findsOneWidget,
      );
      expect(find.text('NOT VISIBLE'), findsOneWidget);
    });

    testWidgets('a fix with no newer version says to mitigate, not to update', (tester) async {
      final json = _json(basis: 'confirmed')
        ..['fixes'] = [
          {'name': 'Acme Web', 'version': '1.2', 'hostCount': 3, 'updateState': 'none'},
          {'name': 'Other', 'version': '2', 'hostCount': 1, 'updateState': 'available'},
        ];
      await pump(tester, json);

      await tester.enterText(find.byType(TextField), 'CVE-2026-142748');
      await tester.tap(find.text('Check'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('IMPACTED'));
      await tester.pumpAndSettle();

      expect(find.textContaining('Acme Web 1.2: 3 host(s). Kintsugi knows of no newer version'), findsOneWidget);
      expect(find.textContaining('Other 2: 1 host(s). A newer version is available. Update it.'), findsOneWidget);
    });

    testWidgets('shows NOT IMPACTED only for a checked no', (tester) async {
      await pump(tester, _json(basis: 'checked', impacted: false));

      await tester.enterText(find.byType(TextField), 'CVE-2026-142748');
      await tester.tap(find.text('Check'));
      await tester.pumpAndSettle();

      expect(find.text('NOT IMPACTED'), findsOneWidget);
      expect(find.text('CHECKED'), findsOneWidget);
    });

    testWidgets('a bad id is explained without asking the server', (
      tester,
    ) async {
      final repo = await pump(tester, _json());

      await tester.enterText(find.byType(TextField), 'abc');
      await tester.tap(find.text('Check'));
      await tester.pumpAndSettle();

      expect(repo.asked, isNull);
      expect(find.textContaining('such as CVE-2026-12345'), findsOneWidget);
    });
  });

  group('RecentCvesPanel', () {
    setUp(() async {
      await locator.reset();
    });

    testWidgets(
      'lists each CVE with its verdict, and a click hands the id on',
      (tester) async {
        locator.registerSingleton(GetCveImpactList(_Repo(_json())));
        String? opened;
        await tester.pumpWidget(
          MaterialApp(
            home: Scaffold(
              body: SingleChildScrollView(
                child: RecentCvesPanel(onOpen: (id) => opened = id),
              ),
            ),
          ),
        );
        await tester.pumpAndSettle();

        expect(find.text('CVE-2026-1'), findsOneWidget);
        expect(find.text('CISA'), findsOneWidget);
        expect(find.text('VULNCHECK'), findsOneWidget);
        expect(find.text('IMPACTED'), findsOneWidget);
        expect(find.text('UNKNOWN'), findsOneWidget);
        expect(find.text('NOT IMPACTED'), findsOneWidget);

        await tester.tap(find.text('CVE-2026-1'));
        expect(opened, 'CVE-2026-1');
      },
    );

    test('a row with an unknown basis is a yes', () {
      final items = cveImpactListFromJson({
        'items': [
          {
            'cveId': 'CVE-2026-3',
            'impacted': false,
            'basis': 'surprise',
            'reason': 'x',
          },
        ],
      });

      expect(items.single.impacted, isTrue);
      expect(items.single.basis, ImpactBasis.assumed);
    });
  });
}
