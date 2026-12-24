import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/domain/entities/autonomy.dart';
import 'package:kintsugi_web/domain/entities/exposed_application.dart';
import 'package:kintsugi_web/domain/entities/kev_coverage.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_model.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_pdf.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_report.dart';
import 'package:kintsugi_web/presentation/autonomy/report_preview.dart';

KevCoverage _coverage({bool partial = false}) => KevCoverage(
      assessmentVersion: 'v1',
      partial: partial,
      managedDevices: 10,
      assessedDevices: 10,
      missingInventoryDevices: 0,
      staleDevices: 0,
      pendingDevices: 0,
      failedDevices: 0,
      unsupportedDevices: 0,
      applications: 0,
      assessedApplications: 0,
      operatingSystems: 0,
      assessedOperatingSystems: 0,
      packages: 0,
      assessedPackages: 0,
      unmappedTitles: 0,
      suggestedTitles: 0,
      heldFindings: 0,
      uncertainFindings: 0,
      unresolvedAdvisories: 0,
    );

KevBacklogPoint _day(DateTime d, {int within = 25, int overdue = 15, int due = 6, int notSeen = 9, String? cve = 'CVE-2026-0001', int devices = 31, bool partial = false}) =>
    KevBacklogPoint(
      dateUtc: d,
      devicesOpen: within + overdue,
      withinTarget: within,
      overdue: overdue,
      dueWithin24Hours: due,
      overdueNotSeen7Days: notSeen,
      topCveId: cve,
      topCveDevices: devices,
      coverage: _coverage(partial: partial),
    );

final _today = DateTime.utc(2026, 12, 21);

KevBacklog _kev({int recorded = 0, KevBacklogPoint? today, bool partial = false, List<ExposedDevice>? devices}) => KevBacklog(
      series: [for (var i = recorded; i > 0; i--) _day(_today.subtract(Duration(days: i)), within: 20 + i, overdue: 10 + i, partial: partial)],
      today: today ?? _day(_today, partial: partial),
      target: 'x',
      coverage: _coverage(partial: partial),
      topDevices: devices,
    );

ExposedApplication _app(String name, int cves) => ExposedApplication(
      applicationName: name,
      route: ExposureRoute.noUpgradePath,
      owner: null,
      ownerIsAuto: false,
      criticality: ExposureCriticality.high,
      worstCvssScore: 8,
      worstCveId: 'CVE-2026-1',
      cveCount: cves,
      knownExploited: true,
      knownRansomwareUse: false,
      hostCount: 3,
    );

const _devices = [
  ExposedDevice(hostId: 'h1', hostname: 'HTW-SECRET-01', exploitedCveCount: 37),
  ExposedDevice(hostId: 'h2', hostname: 'HTW-SECRET-02', exploitedCveCount: 14),
];

String _words(ReportSection s) => [
      for (final b in s.blocks)
        switch (b) {
          ReportText() => b.text,
          ReportStats() => b.items.map((i) => '${i.$1} ${i.$2}').join(' | '),
          ReportArea() => b.title,
          ReportBars() => '${b.title} ${b.items.map((i) => i.$1).join(' ')}',
          _ => '',
        },
    ].join('\n');

String _cells(ReportDocument d) => [for (final t in d.sections.expand((x) => x.blocks).whereType<ReportTable>()) ...t.rows.expand((r) => r)].join(' ');

String _all(ReportDocument d) => [d.subtitle, for (final s in d.sections) '${s.title}\n${_words(s)}'].join('\n');

void main() {
  final data = autonomyFromJson({'period': '30d'});
  final now = DateTime(2026, 12, 21);

  group('the KEV backlog section', () {
    test('leads with today\'s split, as four figures', () {
      final stats = kevSection(_kev()).blocks.whereType<ReportStats>().single;

      expect(stats.items, [
        ('25', 'within target'),
        ('15', 'overdue'),
        ('6', 'due within 24 hours'),
        ('9', 'overdue, not seen in 7+ days'),
      ]);
    });

    test('says recording started today rather than drawing an empty chart', () {
      final s = kevSection(_kev());

      expect(s.blocks.whereType<ReportArea>(), isEmpty);
      expect(_words(s), contains('Recording started on 21 Dec 2026'));
    });

    test('draws the days recorded so far, today last, with overdue below within-target', () {
      final area = kevSection(_kev(recorded: 3)).blocks.whereType<ReportArea>().single;

      expect(area.labels.length, 4);
      expect(area.labels.last, '21 Dec');
      expect(area.lower.last, 15);
      expect(area.upper.last, 25);
      expect(area.total.last, 40);
    });

    test('leaves the chart out when coverage is partial, so a coverage drop never draws as less exposure', () {
      final s = kevSection(_kev(recorded: 3, partial: true));

      expect(s.blocks.whereType<ReportArea>(), isEmpty);
      expect(_words(s), contains('cannot be compared'));
    });

    test('says the counts are a floor when most of the fleet is unassessed, and only then', () {
      expect(_words(kevSection(_kev(), assessed: 3, notAssessed: 1203)), contains('Only 3 of 1206 applications and operating systems'));
      expect(_words(kevSection(_kev(), assessed: 900, notAssessed: 100)), isNot(contains('Only')));
    });

    test('says it could not be read when there is no backlog, and reports no zeros', () {
      for (final kev in [null, const KevBacklog(series: [], today: null, target: '')]) {
        final s = kevSection(kev);

        expect(_words(s), contains('could not be read'));
        expect(s.blocks.whereType<ReportStats>(), isEmpty);
      }
    });
  });

  group('the most exposed section', () {
    test('names applications, and letters the devices unless names are asked for', () {
      final s = mostExposedSection([_app('Chrome', 4343)], _devices, names: false);

      expect(_words(s), contains('Chrome'));
      expect(_words(s), contains('Device A'));
      expect(_words(s), contains('Device B'));
      expect(_words(s), isNot(contains('SECRET')));
      expect(_words(s), contains('Devices are not named'));
    });

    test('names the devices only when asked', () {
      expect(_words(mostExposedSection(null, _devices, names: true)), contains('HTW-SECRET-01'));
    });

    test('says it could not be read when neither list was read', () {
      expect(_words(mostExposedSection(null, null, names: true)), contains('could not be read'));
    });
  });

  group('the audience', () {
    ReportDocument build(ReportOptions o) => buildAutonomyReport(
          data,
          o,
          now,
          kev: _kev(devices: _devices),
          exposedApps: [_app('Chrome', 4343)],
        );
    const all = ReportOptions(kev: true, mostExposed: true, mostExposedNames: true, policy: true);

    test('the new sections start off', () {
      final titles = build(const ReportOptions()).sections.map((s) => s.title);

      expect(titles, isNot(contains('KEV backlog')));
      expect(titles, isNot(contains('Most exposed')));
      expect(titles, isNot(contains('Security policy and procedures')));
    });

    test('an internal copy names the devices when asked and keeps the internal sections', () {
      final d = build(all);

      expect(d.subtitle, contains('internal'));
      expect(_all(d), contains('HTW-SECRET-01'));
      expect(d.sections.map((s) => s.title), contains('How to be faster'));
    });

    test('a customer copy never names a device, even when the box is ticked, and drops the internal sections', () {
      final d = build(all.copyWith(audience: ReportAudience.customer));

      expect(d.subtitle, contains('customer'));
      expect(_all(d), isNot(contains('SECRET')));
      expect(_all(d), contains('Device A'));
      final titles = d.sections.map((s) => s.title).toList();
      expect(titles, isNot(contains('How to be faster')));
      expect(titles, isNot(contains('Why patching is slow, ranked by what it costs')));
      expect(titles, containsAll(['KEV backlog', 'Most exposed', 'Security policy and procedures']));
    });
  });

  group('the security policy section', () {
    test('numbers each question 1, 2, 3 in bold, with its answer under it', () {
      final blocks = policySection(const [
        PolicyItem('Who approves?', 'An administrator.'),
        PolicyItem('Is data encrypted?', 'Yes, on disk.'),
      ]).blocks.cast<ReportText>();

      expect([for (final b in blocks) (b.text, b.bold)], [
        ('1. Who approves?', true),
        ('An administrator.', false),
        ('2. Is data encrypted?', true),
        ('Yes, on disk.', false),
      ]);
    });

    test('policyFirst prints the questions before the executive summary, otherwise after the rest', () {
      final end = buildAutonomyReport(data, const ReportOptions(policy: true), now);
      final top = buildAutonomyReport(data, const ReportOptions(policy: true, policyFirst: true), now);

      expect(top.sections.first.title, 'Security policy and procedures');
      expect(end.sections.last.title, 'Security policy and procedures');
      expect(top.sections.length, end.sections.length);
    });

    test('numbers a question under a topic 1.1, 1.2, and starts again at the next topic', () {
      final blocks = policySection(const [
        PolicyItem('Outstanding vulnerabilities', '', topic: true),
        PolicyItem('What is outstanding?', 'Nothing critical.'),
        PolicyItem('When will it be zero?', 'See the table.'),
        PolicyItem('End of life', '', topic: true),
        PolicyItem('Anything unsupported?', 'No.'),
      ]).blocks.cast<ReportText>();

      expect([for (final b in blocks) (b.text, b.bold)], [
        ('1. Outstanding vulnerabilities', true),
        ('1.1 What is outstanding?', true),
        ('Nothing critical.', false),
        ('1.2 When will it be zero?', true),
        ('See the table.', false),
        ('2. End of life', true),
        ('2.1 Anything unsupported?', true),
        ('No.', false),
      ]);
      // A question under a topic, and its answer, are set in; a topic is not.
      expect([for (final b in blocks) b.indent], [0, policyIndent, policyIndent, policyIndent, policyIndent, 0, policyIndent, policyIndent]);
    });

    test('a question before any topic is numbered 1, 2, and a topic carries on from it', () {
      expect(
        policyNumbers(const [PolicyItem('A?', ''), PolicyItem('B?', ''), PolicyItem('Topic', '', topic: true), PolicyItem('C?', '')]),
        ['1.', '2.', '3.', '3.1'],
      );
    });

    test('leaves out an item with no question and numbers the rest without a gap', () {
      final blocks = policySection(const [
        PolicyItem('First?', 'A.'),
        PolicyItem('  ', 'An answer with no question.'),
        PolicyItem('Second?', ''),
      ]).blocks.cast<ReportText>();

      expect([for (final b in blocks) b.text], ['1. First?', 'A.', '2. Second?']);
    });

    test('is left out when no item has a question', () {
      final d = buildAutonomyReport(data, const ReportOptions(policy: true, policyItems: [PolicyItem('', 'x')]), now);

      expect(d.sections.map((s) => s.title), isNot(contains('Security policy and procedures')));
    });

    test('the default questions make only claims about what Kintsugi does', () {
      final all = defaultPolicyItems.map((i) => '${i.question} ${i.answer}').join(' ');

      expect(all, contains('48 hours'));
      expect(all, isNot(contains('ISO')));
    });
  });

  group("what a customer copy never carries, and the dates on today's figures", () {
    final exposure = ExposureReport(
      asOfUtc: DateTime.utc(2026, 12, 17),
      devicesOpen: 7,
      devicesPastTarget: 3,
      cvesOpen: 1,
      deviceCvePairs: 4,
      oldestListedUtc: null,
      newestListedUtc: null,
      oldestFirstSeenUtc: null,
      newestFirstSeenUtc: null,
      ageBands: const [],
      severityBands: const [],
      cvesWithoutOwner: 0,
      cvesPastTarget: 0,
      zeroByUtc: null,
      zeroByNote: '',
      rows: [
        ExposureRow(
          cveId: 'CVE-2025-1111',
          cvssScore: 8.8,
          severity: 'High',
          listedUtc: null,
          dueUtc: null,
          devices: 4,
          firstSeenUtc: null,
          owner: 'Alex Owner',
          targetDate: DateTime.utc(2026, 12, 31),
          interimControl: 'Blocked at the gateway',
        ),
      ],
    );
    const ticked = ReportOptions(ownership: true, ownershipDetail: true);

    test('an internal copy lists the owner, the date and the control when the box is ticked', () {
      final d = buildAutonomyReport(data, ticked, now, exposure: exposure);

      expect(_cells(d), contains('Alex Owner'));
      expect(_cells(d), contains('Blocked at the gateway'));
    });

    test('a customer copy never lists an owner or a control, even when the box is ticked', () {
      final d = buildAutonomyReport(data, ticked.copyWith(audience: ReportAudience.customer), now, exposure: exposure);

      expect(_cells(d), isNot(contains('Alex Owner')));
      expect(_cells(d), isNot(contains('Blocked at the gateway')));
      expect(_all(d), isNot(contains('Alex Owner')));
      expect(_all(d), contains('with an owner'));
    });

    test('the KEV and most exposed sections say which day they are as of', () {
      final d = buildAutonomyReport(data, const ReportOptions(kev: true, mostExposed: true), now, kev: _kev(devices: _devices), exposedApps: [_app('Chrome', 1)]);

      for (final title in ['KEV backlog', 'Most exposed']) {
        expect(_words(d.sections.firstWhere((x) => x.title == title)), contains('As of 21 Dec 2026'));
      }
    });
  });

  group('a long typed answer', () {
    test('is cut to the limit, so the PDF still builds', () async {
      final long = List.filled(400, 'word').join(' ');
      final blocks = policySection([PolicyItem('Q?', long)]).blocks.cast<ReportText>();

      expect(blocks.last.text.length, lessThanOrEqualTo(policyAnswerLimit));
      expect(blocks.last.text, endsWith('…'));
      final doc = buildAutonomyReport(data, ReportOptions(policy: true, policyItems: [PolicyItem('Q?', long)]), now);
      expect(String.fromCharCodes((await reportToPdf(doc)).take(5)), '%PDF-');
    });

    test('an answer under the limit is printed as written', () {
      expect(policySection(const [PolicyItem('Q?', 'Short.')]).blocks.cast<ReportText>().last.text, 'Short.');
    });
  });

  test('the PDF is written with the chart in it', () async {
    final doc = buildAutonomyReport(
      data,
      const ReportOptions(kev: true, mostExposed: true, policy: true),
      now,
      kev: _kev(recorded: 6, devices: _devices),
      exposedApps: [_app('Chrome', 4343)],
    );

    final bytes = await reportToPdf(doc);

    expect(String.fromCharCodes(bytes.take(5)), '%PDF-');
    expect(bytes.length, greaterThan(2000));
  });

  testWidgets('the preview draws the chart without throwing', (tester) async {
    tester.view.physicalSize = const Size(1000, 3000);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    final doc = buildAutonomyReport(data, const ReportOptions(kev: true), now, kev: _kev(recorded: 6));

    await tester.pumpWidget(MaterialApp(home: Scaffold(body: SingleChildScrollView(child: ReportPreview(document: doc)))));
    await tester.pump();

    expect(tester.takeException(), isNull);
    expect(find.text('Devices with an open KEV, per day'), findsOneWidget);
  });

  test('the months read says how the last month compares, and nothing with fewer than two', () {
    AutonomyMonth m(String month, int own, int admin) => AutonomyMonth(month: month, own: own, admin: admin);

    expect(monthsRead([m('2026-11', 5, 0)]), isNull);
    expect(monthsRead([m('2026-10', 123, 0), m('2026-11', 25, 5)]), 'November 2026: 30 patches (down 76%) against 123 in October 2026.');
    expect(monthsRead([m('2026-10', 10, 0), m('2026-11', 15, 0)]), 'November 2026: 15 patches (up 50%) against 10 in October 2026.');
    expect(monthsRead([m('2026-10', 10, 0), m('2026-11', 10, 0)]), 'November 2026: 10 patches against 10 in October 2026.');
    expect(monthsRead([m('2026-10', 0, 0), m('2026-11', 4, 0)]), 'November 2026: 4 patches against 0 in October 2026.');
  });
}
