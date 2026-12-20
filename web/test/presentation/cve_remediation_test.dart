import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/platform/page_navigator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/widgets/buttons.dart';
import 'package:kintsugi_web/data/models/cve_remediation_mapper.dart';
import 'package:kintsugi_web/domain/entities/cve_remediation.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/vulnerability_usecases.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/cve_remediation_panel.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/vulnerabilities_bloc.dart';

const _cve = 'CVE-2026-0001';

class _Vulns extends Fake implements VulnerabilityRepository {}

class _Remediation extends Fake implements CveRemediationRepository {
  _Remediation(this.results);

  /// One per read, the last repeated; an ApiException is thrown instead.
  final List<Object> results;
  int reads = 0;
  final patched = <String>[];
  int raise = 3;

  @override
  Future<CveRemediation> read(String cveId) async {
    final result = results[reads < results.length ? reads : results.length - 1];
    reads++;
    if (result is ApiException) throw result;
    return result as CveRemediation;
  }

  @override
  Future<int> patchNow(String cveId) async {
    patched.add(cveId);
    return raise;
  }
}

class _Navigator implements PageNavigator {
  final opened = <String>[];

  @override
  void openInNewTab(String url) => opened.add(url);

  @override
  dynamic noSuchMethod(Invocation invocation) => throw UnimplementedError();
}

const _patchable = SubjectRemediation(
  subjectKind: VulnerabilitySubjectKind.application,
  displayName: '7-Zip',
  version: '23.01',
  statuses: [
    RemediationCount(status: RemediationStatus.patchingOnSchedule, hostCount: 4, owner: null),
    RemediationCount(status: RemediationStatus.managedElsewhere, hostCount: 1, owner: 'NinjaOne'),
  ],
);

CveRemediation _remediation({
  bool automatic = false,
  bool kev = false,
  DateTime? from,
  int patchNow = 4,
  bool containment = false,
  List<CveReference> references = const [],
  ContainmentDraft? draft,
  bool draftExpected = false,
}) =>
    CveRemediation(
      cveId: _cve,
      automaticallyForced: automatic,
      usesDetectionClock: kev,
      coverageIncomplete: kev,
      forcedFromUtc: from,
      subjects: const [_patchable],
      patchNowHostCount: patchNow,
      needsContainment: containment,
      steps: containment
          ? const [
              ContainmentStep(text: 'CISA’s required action: Apply updates.', basis: ContainmentBasis.cisa),
              ContainmentStep(text: 'Block inbound access.', basis: ContainmentBasis.cvssVector),
              ContainmentStep(text: 'Send it to the owner.', basis: ContainmentBasis.kintsugi),
            ]
          : const [],
      references: references,
      draft: draft,
      draftExpected: draftExpected,
    );

void main() {
  late _Navigator navigator;
  late _Remediation repo;

  setUp(() => locator.registerSingleton<PageNavigator>(navigator = _Navigator()));
  tearDown(() => locator.reset());

  Future<VulnerabilitiesBloc> pump(WidgetTester tester, List<Object> results) async {
    repo = _Remediation(results);
    final vulns = _Vulns();
    final bloc = VulnerabilitiesBloc(
      getOverview: GetVulnerabilityOverview(vulns),
      markNotAffected: MarkCveNotAffected(vulns),
      removeNotAffected: RemoveCveNotAffected(vulns),
      getRemediation: GetCveRemediation(repo),
      patchCveNow: PatchCveNow(repo),
    );
    addTearDown(bloc.close);
    tester.view.physicalSize = const Size(1000, 2400);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: Scaffold(
        body: SingleChildScrollView(
          child: BlocProvider.value(value: bloc, child: const CveRemediationPanel(cveId: _cve)),
        ),
      ),
    ));
    bloc.add(const VulnerabilitiesRowExpansionToggled(_cve));
    await tester.pumpAndSettle();
    return bloc;
  }

  test('the mapper reads every field; an unknown status reads as no fix yet and an unknown basis as Kintsugi', () {
    final r = cveRemediationFromJson({
      'cveId': _cve,
      'automaticallyForced': true,
      'forcedFromUtc': '2026-12-05T00:00:00+00:00',
      'subjects': [
        {
          'subjectKind': 1,
          'displayName': 'macOS',
          'version': '14.5',
          'statuses': [
            {'status': 'ManagedElsewhere', 'hostCount': 2, 'owner': 'NinjaOne'},
            {'status': 'SomethingNew', 'hostCount': 1, 'owner': null},
          ],
        },
      ],
      'patchNowHostCount': 7,
      'needsContainment': true,
      'steps': [
        {'text': 'Do this.', 'basis': 'Cisa'},
        {'text': 'And that.', 'basis': 'FromTheFuture'},
      ],
      'references': [
        {'url': 'https://vendor.example/a', 'tags': ['Mitigation', 'Patch']},
      ],
      'draft': {
        'steps': ['Block it.'],
        'sources': ['https://vendor.example/a'],
        'draftedUtc': '2026-12-18T01:00:00+00:00',
        'model': 'model-x',
      },
      'draftExpected': false,
    });

    expect(r.cveId, _cve);
    expect(r.automaticallyForced, isTrue);
    expect(r.forcedFromUtc!.toUtc(), DateTime.utc(2026, 12, 5));
    expect(r.subjects.single.subjectKind, VulnerabilitySubjectKind.operatingSystem);
    expect((r.subjects.single.displayName, r.subjects.single.version), ('macOS', '14.5'));
    expect(r.subjects.single.statuses.first.status, RemediationStatus.managedElsewhere);
    expect((r.subjects.single.statuses.first.hostCount, r.subjects.single.statuses.first.owner), (2, 'NinjaOne'));
    expect(r.subjects.single.statuses.last.status, RemediationStatus.noFixYet);
    expect(r.patchNowHostCount, 7);
    expect(r.needsContainment, isTrue);
    expect(r.steps.first.basis, ContainmentBasis.cisa);
    expect(r.steps.last.basis, ContainmentBasis.kintsugi);
    expect(r.references.single.tags, ['Mitigation', 'Patch']);
    expect(r.draft!.steps, ['Block it.']);
    expect(r.draft!.sources, ['https://vendor.example/a']);
    expect(r.draft!.draftedUtc.toUtc(), DateTime.utc(2026, 12, 18, 1));
    expect(r.draft!.model, 'model-x');
    expect(r.draftExpected, isFalse);
    expect(cveRemediationFromJson({}).draft, isNull);
  });

  test('the mapper reads each status line\u2019s hosts; a missing or null hosts list is empty', () {
    final r = cveRemediationFromJson({
      'subjects': [
        {
          'subjectKind': 0,
          'displayName': 'App',
          'version': '1',
          'statuses': [
            {
              'status': 'Offline',
              'hostCount': 1,
              'owner': null,
              'hosts': [
                {
                  'hostId': 'h-1',
                  'hostname': 'pc-1',
                  'lastLoggedInUser': 'test.user',
                  'assignedShortName': 'Alex E.',
                  'lastSeenUtc': '2026-12-20T01:00:00+00:00',
                  'assetStatus': 'In use',
                },
              ],
            },
            {'status': 'ReviewFix', 'hostCount': 1, 'owner': null},
            {'status': 'NoFixYet', 'hostCount': 1, 'owner': null, 'hosts': null},
          ],
        },
      ],
    });
    final statuses = r.subjects.single.statuses;
    final host = statuses.first.hosts.single;
    expect((host.hostId, host.hostname, host.lastLoggedInUser, host.assignedShortName, host.assetStatus),
        ('h-1', 'pc-1', 'test.user', 'Alex E.', 'In use'));
    expect(host.lastSeenUtc!.toUtc(), DateTime.utc(2026, 12, 20, 1));
    expect(statuses[1].hosts, isEmpty);
    expect(statuses[2].hosts, isEmpty);
  });

  testWidgets('hosts render under their status line; a missing value is a dash; 12 hosts show 10 then all 12', (tester) async {
    final hosts = [
      const RemediationHost(
        hostId: 'h-0',
        hostname: 'pc-00',
        lastLoggedInUser: 'test.user',
        assignedShortName: 'Alex E.',
        assetStatus: 'In use',
      ),
      for (var i = 1; i < 12; i++) RemediationHost(hostId: 'h-$i', hostname: 'pc-${i.toString().padLeft(2, '0')}'),
    ];
    final r = CveRemediation(
      cveId: _cve,
      automaticallyForced: false,
      forcedFromUtc: null,
      subjects: [
        SubjectRemediation(
          subjectKind: VulnerabilitySubjectKind.application,
          displayName: '7-Zip',
          version: '23.01',
          statuses: [RemediationCount(status: RemediationStatus.reviewFix, hostCount: 12, owner: null, hosts: hosts)],
        ),
      ],
      patchNowHostCount: 0,
      needsContainment: false,
      steps: const [],
      references: const [],
      draft: null,
      draftExpected: false,
    );
    await pump(tester, [r]);

    expect(find.text('DEVICE'), findsOneWidget);
    expect(find.text('ASSET STATUS'), findsOneWidget);
    expect(find.text('pc-00'), findsOneWidget);
    expect(find.text('test.user'), findsOneWidget);
    expect(find.text('Alex E.'), findsOneWidget);
    expect(find.text('In use'), findsOneWidget);
    expect(find.text('—'), findsWidgets); // the nulls on every other row
    expect(find.text('pc-09'), findsOneWidget);
    expect(find.text('pc-10'), findsNothing);
    expect(find.text('Show all 12 hosts'), findsOneWidget);

    await tester.tap(find.text('Show all 12 hosts'));
    await tester.pumpAndSettle();

    expect(find.text('pc-11'), findsOneWidget);
    expect(find.text('Show fewer'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('a CVE that is not automatic says it is patched in each host’s cycle, and still offers Patch now', (tester) async {
    await pump(tester, [_remediation()]);

    expect(find.text('FIXING IT'), findsOneWidget);
    expect(find.text('Kintsugi patches this in each host’s normal cycle.'), findsOneWidget);
    expect(find.text('Patch now'), findsOneWidget);
    expect(find.text('7-Zip 23.01'), findsOneWidget);
    expect(find.text('4 hosts: have a signed update waiting and take it in their normal cycle'), findsOneWidget);
    expect(find.text('1 host: are patched by NinjaOne, not Kintsugi'), findsOneWidget);
    expect(find.text('CONTAINING IT'), findsNothing);
  });

  testWidgets('a critical CVE shows the earliest eligible date', (tester) async {
    final future = DateTime.now().add(const Duration(days: 2));
    await pump(tester, [_remediation(automatic: true, from: future)]);
    expect(find.textContaining('Eligible for automatic patching from '), findsOneWidget);
  });

  testWidgets('a past eligibility date does not claim a run occurred', (tester) async {
    await pump(tester, [_remediation(automatic: true, from: DateTime.now().subtract(const Duration(days: 2)))]);
    expect(find.textContaining('if a verified fix is available.'), findsOneWidget);
    expect(find.textContaining('has been raised'), findsNothing);
  });

  test('reads a per-device KEV clock and an unverified fix', () {
    final r = cveRemediationFromJson({
      'usesDetectionClock': true,
      'coverageIncomplete': true,
      'subjects': [
        {
          'statuses': [
            {'status': 'ReviewFix', 'hostCount': 1},
          ],
        },
      ],
    });
    expect(r.usesDetectionClock && r.coverageIncomplete, isTrue);
    expect(r.forcedFromUtc, isNull);
    expect(r.subjects.single.statuses.single.status, RemediationStatus.reviewFix);
    expect(r.subjects.single.statuses.single.status.isPatchable, isFalse);
  });

  testWidgets('a KEV explains device timing and incomplete coverage even if an old fleet date is supplied', (
    tester,
  ) async {
    await pump(tester, [_remediation(automatic: true, kev: true, from: DateTime.utc(2011), patchNow: 0)]);
    expect(find.textContaining('older than 48 hours on that device'), findsOneWidget);
    expect(find.textContaining('Coverage is incomplete.'), findsOneWidget);
    expect(find.textContaining('2011'), findsNothing);
    final button = tester.widget<SecondaryButton>(find.byType(SecondaryButton));
    expect(button.onPressed, isNull);
    expect(button.tooltip, 'No eligible host has a verified fix waiting.');
  });

  testWidgets('Patch now is disabled at zero hosts, and says why', (tester) async {
    await pump(tester, [_remediation(patchNow: 0)]);

    final button = tester.widget<SecondaryButton>(find.byType(SecondaryButton));
    expect(button.onPressed, isNull);
    expect(button.tooltip, 'No host has a signed update waiting for it.');
  });

  testWidgets('Patch now confirms with the host count and the five-minute warning, then calls and reloads', (tester) async {
    await pump(tester, [_remediation(), _remediation(patchNow: 0)]);

    await tester.tap(find.text('Patch now'));
    await tester.pumpAndSettle();
    expect(find.text('Patch 4 hosts now?'), findsOneWidget);
    expect(find.textContaining('five minutes'), findsOneWidget);

    // Cancelling calls nothing.
    await tester.tap(find.text('Cancel'));
    await tester.pumpAndSettle();
    expect(repo.patched, isEmpty);

    await tester.tap(find.text('Patch now'));
    await tester.pumpAndSettle();
    await tester.tap(find.descendant(of: find.byType(AlertDialog), matching: find.text('Patch now')));
    await tester.pumpAndSettle();

    expect(repo.patched, [_cve]);
    expect(repo.reads, 2);
    expect(find.text('Patch now raised on 3 hosts.'), findsOneWidget);
  });

  testWidgets('containment shows its numbered steps with their basis, the links, and the AI draft labelled as one', (tester) async {
    await pump(tester, [
      _remediation(
        containment: true,
        references: const [
          CveReference(url: 'https://vendor.example/advisory', tags: ['Vendor Advisory']),
          CveReference(url: 'http://insecure.example/x', tags: ['Patch']),
          CveReference(url: 'javascript:alert(1)', tags: ['Patch']),
        ],
        draft: ContainmentDraft(
          steps: const ['Block port 443.', 'Remove it.'],
          sources: const ['https://vendor.example/advisory', 'http://insecure.example/y'],
          draftedUtc: DateTime.utc(2026, 12, 18, 1),
          model: 'model-x',
        ),
      ),
    ]);

    expect(find.text('CONTAINING IT'), findsOneWidget);
    expect(find.text('1.'), findsNWidgets(2)); // rule steps and draft steps each number from one
    expect(find.text('CISA’s required action: Apply updates.'), findsOneWidget);
    expect(find.text('CISA'), findsOneWidget);
    expect(find.text('From the CVSS score'), findsOneWidget);
    expect(find.text('Kintsugi'), findsOneWidget);
    expect(find.textContaining('Drafted by AI from the sources it cites, '), findsOneWidget);
    expect(find.textContaining('Check them before acting.'), findsOneWidget);
    expect(find.text('Block port 443.'), findsOneWidget);

    // Only https links are shown at all, and tapping opens in a new tab.
    expect(find.text('http://insecure.example/x'), findsNothing);
    expect(find.text('javascript:alert(1)'), findsNothing);
    expect(find.text('http://insecure.example/y'), findsNothing);
    await tester.tap(find.text('https://vendor.example/advisory').first);
    expect(navigator.opened, ['https://vendor.example/advisory']);
  });

  testWidgets('a draft that is still to come says so', (tester) async {
    await pump(tester, [_remediation(containment: true, draftExpected: true)]);

    expect(find.text('An AI draft of CVE-specific steps is written within the hour.'), findsOneWidget);
  });

  testWidgets('an error offers Try again, which asks again', (tester) async {
    await pump(tester, [const ApiException('boom'), _remediation()]);

    expect(find.text('boom'), findsOneWidget);
    await tester.tap(find.text('Try again'));
    await tester.pumpAndSettle();

    expect(find.text('FIXING IT'), findsOneWidget);
  });
}
