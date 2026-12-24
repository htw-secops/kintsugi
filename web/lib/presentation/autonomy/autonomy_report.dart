import 'package:intl/intl.dart';

import '../../domain/entities/autonomy.dart';
import '../../domain/entities/exposed_application.dart';
import 'autonomy_model.dart';

/// Who reads the report. A customer's copy leaves out the internal sections (why patching is slow, how to be
/// faster) and never names a device, whatever else is ticked.
enum ReportAudience { internal, customer }

/// One question a customer asks and the answer to print under it. A [topic] is a heading with no answer: the questions
/// after it are numbered under it (1, 1.1, 1.2, then 2, 2.1).
class PolicyItem {
  const PolicyItem(this.question, this.answer, {this.topic = false});

  /// The question, or the heading for a topic.
  final String question;
  final String answer;
  final bool topic;
}

/// The questions a customer's questionnaire usually asks. Every answer is something Kintsugi does; the administrator
/// edits, removes or adds to them on the Report tab before sending, because the policy itself is theirs.
const defaultPolicyItems = [
  PolicyItem(
    'How quickly are exploited vulnerabilities fixed?',
    'A device is overdue when an exploited vulnerability (CISA Known Exploited Vulnerabilities) has been open on it for '
        'more than 48 hours since Kintsugi first detected it.',
  ),
  PolicyItem(
    'How do you know what is exposed?',
    'Every managed device reports its installed software to Kintsugi, which matches it to the National Vulnerability '
        'Database and to CISA\'s catalogue of exploited vulnerabilities.',
  ),
  PolicyItem(
    'Who answers for each exploited vulnerability?',
    'Each one can be given an owner, a target date and an interim control that protects devices until it is fixed.',
  ),
  PolicyItem(
    'What happens when no patch exists?',
    'The interim control is recorded, and the owner and target date show who is accountable until it is fixed.',
  ),
];

/// What goes into the report. Each section can be left out; the commentary is the one part that is
/// written by a person rather than worked out.
class ReportOptions {
  const ReportOptions({
    this.audience = ReportAudience.internal,
    this.kev = false,
    this.mostExposed = false,
    this.mostExposedNames = false,
    this.policy = false,
    this.policyItems = defaultPolicyItems,
    this.policyFirst = false,
    this.summary = true,
    this.kpis = true,
    this.causes = true,
    this.health = true,
    this.faster = true,
    this.trends = true,
    this.chart = true,
    this.windows = false,
    this.mac = false,
    this.linux = false,
    this.exposure = false,
    this.exposureCves = false,
    this.ownership = false,
    this.ownershipDetail = false,
    this.osSupport = false,
    this.osSupportRows = false,
    this.commentary = '',
  });

  final ReportAudience audience;

  /// The KEV backlog section, and the most exposed applications and devices. Device names are a second choice,
  /// and a customer's copy ignores it.
  final bool kev;
  final bool mostExposed;
  final bool mostExposedNames;

  /// The security policy section: [policyItems] printed in order, numbered, as written. An item with no question is left out.
  final bool policy;
  final List<PolicyItem> policyItems;

  /// Print the policy section before everything else, for a customer who wants the answers first. Off: after the rest, before commentary.
  final bool policyFirst;

  final bool summary;
  final bool kpis;
  final bool causes;
  final bool health;
  final bool faster;
  final bool trends;
  final bool chart;

  /// The operating system updates table, one row per system ticked. A system whose card could not be read has no row.
  final bool windows;
  final bool mac;
  final bool linux;
  /// The three sections added for a customer's questionnaire. All start off, and so does the detail inside each: a
  /// section that lists CVEs, names people or lists operating systems is something a person chooses to hand over.
  final bool exposure;
  final bool exposureCves;
  final bool ownership;
  final bool ownershipDetail;
  final bool osSupport;
  final bool osSupportRows;
  final String commentary;

  ReportOptions copyWith({
    ReportAudience? audience,
    bool? kev,
    bool? mostExposed,
    bool? mostExposedNames,
    bool? policy,
    List<PolicyItem>? policyItems,
    bool? policyFirst,
    bool? summary,
    bool? kpis,
    bool? causes,
    bool? health,
    bool? faster,
    bool? trends,
    bool? chart,
    bool? exposure,
    bool? exposureCves,
    bool? ownership,
    bool? ownershipDetail,
    bool? osSupport,
    bool? osSupportRows,
    bool? windows,
    bool? mac,
    bool? linux,
    String? commentary,
  }) =>
      ReportOptions(
        audience: audience ?? this.audience,
        kev: kev ?? this.kev,
        mostExposed: mostExposed ?? this.mostExposed,
        mostExposedNames: mostExposedNames ?? this.mostExposedNames,
        policy: policy ?? this.policy,
        policyItems: policyItems ?? this.policyItems,
        policyFirst: policyFirst ?? this.policyFirst,
        summary: summary ?? this.summary,
        kpis: kpis ?? this.kpis,
        causes: causes ?? this.causes,
        health: health ?? this.health,
        faster: faster ?? this.faster,
        trends: trends ?? this.trends,
        chart: chart ?? this.chart,
        windows: windows ?? this.windows,
        mac: mac ?? this.mac,
        linux: linux ?? this.linux,
        exposure: exposure ?? this.exposure,
        exposureCves: exposureCves ?? this.exposureCves,
        ownership: ownership ?? this.ownership,
        ownershipDetail: ownershipDetail ?? this.ownershipDetail,
        osSupport: osSupport ?? this.osSupport,
        osSupportRows: osSupportRows ?? this.osSupportRows,
        commentary: commentary ?? this.commentary,
      );
}

/// One block of a report. The same model is drawn on screen (the preview) and written to the PDF, so
/// what a person checks is what they download.
sealed class ReportBlock {
  const ReportBlock();
}

final class ReportText extends ReportBlock {
  const ReportText(this.text, {this.muted = false, this.bold = false, this.indent = 0});

  final String text;
  final bool muted;
  final bool bold;

  /// Space in from the left, in points, so a question under a topic (5.1) sits in from its heading.
  final double indent;
}

final class ReportBullets extends ReportBlock {
  const ReportBullets(this.items);

  final List<String> items;
}

final class ReportStats extends ReportBlock {
  const ReportStats(this.items);

  /// (big value, label).
  final List<(String, String)> items;
}

/// A table. A cell can be given a status colour with [statusColumns]: the column index maps to the
/// per-row status ("R", "A", "G") of the same row, drawn with the word as well as the colour.
final class ReportTable extends ReportBlock {
  const ReportTable(this.headers, this.rows, {this.statuses = const {}, this.weights});

  final List<String> headers;

  /// How wide each column is relative to the others. Equal when null, which squeezes a number column to
  /// the width of a paragraph column.
  final List<double>? weights;
  final List<List<String>> rows;

  /// Column index to the status of each row ("R", "A", "G", "I"), to colour that column's cells.
  final Map<int, List<String>> statuses;
}

/// Stacked columns, one per day or month: own schedule below, started by an administrator above.
final class ReportColumns extends ReportBlock {
  const ReportColumns(
    this.title,
    this.bars, {
    this.ownLabel = 'own schedule',
    this.adminLabel = 'started by an administrator',
  });

  final String title;

  /// What the lower and the upper part of each column mean. The Autonomy defaults unless a report
  /// counts something else (the device report counts shutdowns and hardware errors).
  final String ownLabel;
  final String adminLabel;

  /// (label, own, admin).
  final List<(String, int, int)> bars;
}

/// Horizontal bars, sorted by the caller, each with its value written at the end.
final class ReportBars extends ReportBlock {
  const ReportBars(this.title, this.items, {this.unit = ''});

  final String title;
  final List<(String, double)> items;
  final String unit;
}

/// One series with a dashed target line.
final class ReportLine extends ReportBlock {
  const ReportLine(this.title, this.labels, this.values, {this.target, this.targetLabel = '', this.suffix = ''});

  final String title;
  final List<String> labels;
  final List<double> values;
  final double? target;
  final String targetLabel;
  final String suffix;
}

/// Two series drawn one above the other as areas: [lower] at the bottom and [upper] stacked on it, one value per label.
/// For the KEV backlog, where the devices within target sit on the overdue ones.
final class ReportArea extends ReportBlock {
  const ReportArea(this.title, this.labels, this.lower, this.upper, {required this.lowerLabel, required this.upperLabel});

  final String title;
  final List<String> labels;
  final List<double> lower;
  final List<double> upper;
  final String lowerLabel;
  final String upperLabel;

  List<double> get total => [for (var i = 0; i < lower.length; i++) lower[i] + upper[i]];
}

class ReportSection {
  const ReportSection(this.title, this.blocks);

  final String title;
  final List<ReportBlock> blocks;
}

class ReportDocument {
  const ReportDocument({required this.title, required this.subtitle, required this.sections});

  final String title;
  final String subtitle;
  final List<ReportSection> sections;
}

/// Turns the Autonomy data into the general report: why patching is slow and what to do about it, with
/// no list of devices. Pure, so it is tested without a screen or a browser.
/// The Windows, Mac and Linux cards as they stood when the report was made. A null one is left out of the report.
class ReportUpdates {
  const ReportUpdates({this.windows, this.mac, this.linux});

  final WindowsUpdateStatus? windows;
  final SystemUpdateStatus? mac;
  final SystemUpdateStatus? linux;
}

String _percent(int part, int whole) => whole == 0 ? '0%' : '${(part * 100 / whole).round()}%';

/// One row per ticked system, same columns for each, so the systems can be read side by side.
List<List<String>> _updateRows(ReportOptions options, ReportUpdates updates) {
  final rows = <List<String>>[];
  final w = updates.windows;
  if (options.windows && w != null) {
    rows.add([
      'Windows', '${w.onlinePcs}', '${w.current} (${_percent(w.current, w.onlinePcs)})', '${w.dueSoon}', '${w.behind + w.oldBuild}',
      '${w.restartPending}', '${w.updateFailed}', '${w.cannotTell}', '${w.updatedLast24Hours}', '${w.offlineBehind}',
    ]);
  }

  for (final (on, s) in [(options.mac, updates.mac), (options.linux, updates.linux)]) {
    if (on && s != null) {
      rows.add([
        s.system, '${s.onlineDevices}', '${s.current} (${_percent(s.current, s.onlineDevices)})', '${s.dueSoon}', '${s.behind}',
        '${s.restartPending}', '${s.updateFailed}', '${s.cannotTell}', '${s.updatedLast24Hours}', '${s.offlineBehind}',
      ]);
    }
  }

  return rows;
}

ReportDocument buildAutonomyReport(
  Autonomy data,
  ReportOptions options,
  DateTime now, {
  ExposureReport? exposure,
  EndOfLifeReport? endOfLife,
  KevBacklog? kev,
  int? assessed,
  int? notAssessed,
  List<ExposedApplication>? exposedApps,
  ReportUpdates updates = const ReportUpdates(),
}) {
  final internal = options.audience == ReportAudience.internal;
  final period = data.period == AutonomyPeriod.month && data.month != null ? monthLabel(data.month!) : data.period.label;
  final sections = <ReportSection>[];
  final measured = data.causes.where((c) => c.measured && c.devices > 0).toList()
    ..sort((a, b) => b.deviceDays.compareTo(a.deviceDays));

  if (options.summary) {
    final reds = data.kpis.where((k) => k.status == 'R').length;
    final ambers = data.kpis.where((k) => k.status == 'A').length;
    final greens = data.kpis.where((k) => k.status == 'G').length;
    final p = data.patches;
    final delayedPct = data.totalHosts == 0 ? 0 : (data.devicesDelayed * 100 / data.totalHosts);
    final top = measured.isEmpty ? null : measured.first;
    sections.add(ReportSection('Executive summary', [
      ReportStats([
        ('$reds', 'in treatment'),
        ('$ambers', 'on watch'),
        ('$greens', 'on target'),
        ('${data.devicesDelayed}', 'of ${data.totalHosts} devices delayed (${delayedPct.toStringAsFixed(1)}%)'),
      ]),
      ReportText(
        '${NumberFormat.decimalPattern().format(p.total)} patches landed in the period, ${p.percent(p.ownSchedule)}% '
        "on the devices' own schedule. About ${data.totalDeviceDays.round()} device-days of patching were lost to "
        '${measured.length} cause${measured.length == 1 ? '' : 's'}'
        '${top == null ? '.' : ', and the largest is "${top.title}" at ${top.sharePercent}% of that.'}',
      ),
      if (data.historyStartsUtc != null)
        ReportText(
          'History starts ${DateFormat('yyyy-MM-dd').format(data.historyStartsUtc!.toLocal())}. Nothing before that can be rebuilt.',
          muted: true,
        ),
    ]));
  }

  if (options.kpis) {
    sections.add(ReportSection('KPIs and RAG bands', [
      const ReportText(
        'Green is at or inside the target, amber within tolerance, red outside it. The bands are fixed.',
        muted: true,
      ),
      ReportTable(
        const ['KPI', 'Category', 'Green', 'Amber', 'Red', 'Now', 'Prior', 'Change', 'Status'],
        [
          for (final k in data.kpis)
            [
              k.definition,
              k.category,
              bandsOf(k).green,
              bandsOf(k).amber,
              bandsOf(k).red,
              kpiValue(k),
              k.prior == null ? '—' : kpiValue(k, k.prior),
              kpiChange(k),
              statusWord(k.status),
            ],
        ],
        statuses: {
          5: [for (final k in data.kpis) k.status],
          7: [for (final k in data.kpis) kpiChangeStatus(k)],
          8: [for (final k in data.kpis) k.status],
        },
        weights: const [4, 1.3, 0.8, 0.8, 0.8, 0.8, 0.8, 0.9, 1],
      ),
    ]));
  }

  if (options.causes && internal) {
    sections.add(ReportSection('Why patching is slow, ranked by what it costs', [
      const ReportText(
        'Cost is device-days of waiting: for each affected device, the days it has been waiting or failing, added '
        'up. It ranks causes by how much patching they slow down, not by how many devices they touch.',
        muted: true,
      ),
      if (measured.isNotEmpty) ReportBars('Device-days of delay by cause', [for (final c in measured) (c.title, c.deviceDays)]),
      if (measured.isNotEmpty)
        ReportTable(
          const ['Cause', 'Devices', 'Share of delay', 'Why it happens', 'How it slows patching', 'How to remediate'],
          [
            for (final c in measured)
              [
                c.title,
                '${c.devices}${data.totalHosts == 0 ? '' : ' (${(c.devices * 100 / data.totalHosts).toStringAsFixed(1)}%)'}',
                '${c.sharePercent}%',
                c.explanation ?? '',
                howItSlows(c),
                fixFor(c),
              ],
          ],
          weights: const [2, 1.2, 1, 4, 4, 4],
        )
      else
        const ReportText('Nothing is holding patching up right now.'),
      const ReportText(
        'Not measured yet: the person delaying a patch (Delay clicks, the delay budget), a host holding a patch '
        'because the screen is locked. They are decided on the host, so they are not in this ranking.',
        muted: true,
      ),
    ]));
  }

  final ai = data.aiCost;
  if (options.causes && internal && ai != null) {
    final perPatch = data.patches.total == 0 ? '-' : 'US\$ ${(ai.totalUsd / data.patches.total).toStringAsFixed(3)}';
    sections.add(ReportSection('What the automation costs', [
      ReportStats([
        ('US\$ ${ai.totalUsd.toStringAsFixed(2)}', 'AI spend in the period'),
        (NumberFormat.decimalPattern().format(data.patches.total), 'patches landed'),
        (perPatch, 'AI cost per patch'),
      ]),
      if (ai.topApplications.isNotEmpty)
        ReportText(
          'Dearest applications: ${[for (final a in ai.topApplications) '${a.subject} US\$ ${a.costUsd.toStringAsFixed(2)} (${a.calls} call${a.calls == 1 ? '' : 's'})'].join(', ')}.',
        ),
      const ReportText('Costs are estimates from the tokens each provider reported.', muted: true),
    ]));
  }

  if (options.health) {
    final h = data.deviceHealth;
    sections.add(ReportSection('Device health', [
      ReportStats([
        ('${h.unstable}', 'unstable'),
        ('${h.watch}', 'to watch'),
        ('${data.totalHosts - h.unstable - h.watch}', 'with nothing to report'),
      ]),
      ReportText(
        h.unstable + h.watch == 0
            ? 'No device has shut down by itself or logged a hardware error in the last 30 days, among the devices whose '
                'agent reports it.'
            : '${h.unstable} device${h.unstable == 1 ? '' : 's'} unstable and ${h.watch} to watch. An unstable device that '
                'shuts down with no blue screen and logs its own hardware errors almost always has a hardware fault: '
                'give the person a loaner, copy off what is only on it, and raise a warranty claim.',
      ),
      const ReportText(deviceHealthRule, muted: true),
    ]));
  }

  final updateRows = _updateRows(options, updates);
  if (updateRows.isNotEmpty) {
    sections.add(ReportSection('Operating system updates, right now', [
      ReportTable(
        const ['System', 'Online', 'Current', 'Due soon', 'Behind', 'Restart pending', 'Update failed', 'Cannot tell', 'Updated in 24 hours', 'Offline and behind'],
        updateRows,
      ),
      ReportText(
        'Online devices only, except the last two columns. Servers are left out. On Windows, Behind includes PCs on a build '
        'Microsoft no longer services and Due soon is inside ${updates.windows?.graceDays ?? 14} days of the newest update. On macOS and Linux, Due soon is an update '
        'waiting less than ${updates.mac?.graceHours ?? updates.linux?.graceHours ?? 24} hours and Behind is one waiting longer.',
        muted: true,
      ),
    ]));
  }

  if (options.faster && internal) {
    final actions = speedActions(data);
    sections.add(ReportSection('How to be faster', [
      const ReportText(
        "In order of delay recovered, using only what is measured above. These are the causes' own fixes, not "
        'estimates of speed-up.',
        muted: true,
      ),
      if (actions.isEmpty)
        const ReportText('Nothing to do right now.')
      else
        ReportTable(
          const ['#', 'Action', 'Devices cleared', 'Delay recovered', 'Effort'],
          [
            for (var i = 0; i < actions.length; i++)
              [
                '${i + 1}',
                actions[i].title,
                '${actions[i].devices}',
                '${actions[i].deviceDays} device-days (${actions[i].sharePercent}%)',
                actions[i].effort,
              ],
          ],
          weights: const [0.4, 5, 1, 2.2, 2.5],
        ),
    ]));
  }

  if (options.trends) {
    final blocks = <ReportBlock>[];
    for (final id in trendKpis) {
      final kpi = data.kpis.where((k) => k.id == id).firstOrNull;
      final points = data.historyOf(id);
      if (kpi == null || points.length < 2) continue;
      blocks.add(ReportLine(
        kpi.definition,
        [for (final p in points) DateFormat('d MMM').format(p.dateUtc.toLocal())],
        [for (final p in points) p.value],
        target: kpi.green,
        targetLabel: 'target ${bandsOf(kpi).green}',
        suffix: kpi.isPercent ? '%' : '',
      ));
    }
    sections.add(ReportSection('Trends against the target', [
      if (blocks.isEmpty)
        ReportText(
          'History is building. Kintsugi records each figure once a day, so a trend needs at least two days of '
          'snapshots. ${data.kpiHistory.isEmpty ? 'The first one is recorded when the server has been running for a few minutes.' : ''}',
          muted: true,
        )
      else
        const ReportText('The dashed line is the green target.', muted: true),
      ...blocks,
    ]));
  }

  if (options.chart) {
    final daily = data.buckets.length > 1;
    final read = monthsRead(data.months);
    // A period with no patches would draw a row of empty slots that says nothing, so it says so in words instead.
    final none = data.buckets.every((b) => b.own + b.admin == 0);
    sections.add(ReportSection('Patches over time', [
      if (!none)
        ReportColumns(
          'Patches per ${daily ? 'day' : 'period'}',
          [for (final b in data.buckets) (DateFormat(data.buckets.length <= 7 ? 'E' : 'd').format(b.startUtc), b.own, b.admin)],
        ),
      ReportText(
        none
            ? 'No patches landed in this period.'
            : '${NumberFormat.decimalPattern().format(data.patches.total)} patches in the period, '
                '${NumberFormat.decimalPattern().format(data.patches.adminStarted)} started by an administrator.',
        muted: true,
      ),
      if (read != null) ReportText(read, bold: true),
      if (data.months.length > 1)
        ReportColumns('Patches per month', [for (final m in data.months) (monthShort(m.month), m.own, m.admin)]),
    ]));
  }

  if (options.kev) sections.add(kevSection(kev, assessed: assessed, notAssessed: notAssessed, asOf: now));
  if (options.mostExposed) {
    sections.add(mostExposedSection(exposedApps, kev?.topDevices, names: internal && options.mostExposedNames, asOf: now));
  }
  if (options.exposure) sections.add(_exposureSection(exposure, options.exposureCves));
  if (options.ownership) sections.add(_ownershipSection(exposure, internal && options.ownershipDetail));
  if (options.osSupport) sections.add(_osSupportSection(endOfLife, options.osSupportRows));
  if (options.policy && options.policyItems.any((i) => i.question.trim().isNotEmpty)) {
    final policySectionBlock = policySection(options.policyItems);
    options.policyFirst ? sections.insert(0, policySectionBlock) : sections.add(policySectionBlock);
  }

  if (options.commentary.trim().isNotEmpty) {
    sections.add(ReportSection('Commentary', [ReportText(options.commentary.trim())]));
  }

  return ReportDocument(
    title: 'Patching report',
    subtitle: '$period · prepared ${DateFormat('yyyy-MM-dd').format(now)} · ${internal ? 'internal' : 'customer'}',
    sections: sections,
  );
}

/// The most CVE or operating-system rows a report lists. The full list is on the CSV downloads; a questionnaire answer
/// that runs to pages is not one a person reads.
const reportDetailLimit = 100;

String _day(DateTime? d, [String none = 'not set']) => d == null ? none : DateFormat('d MMM yyyy').format(d.toLocal());

/// These two sections are today's figures, read when the report is prepared, so they say which day.
String _asOf(DateTime d) => 'As of ${DateFormat('d MMM yyyy').format(d)}: these are the figures on that day, not a trend.';

/// A target date is a calendar day, so it is shown as stored: `toLocal` would show the day before west of UTC.
String _calendarDay(DateTime? d) => d == null ? 'not set' : DateFormat('d MMM yyyy').format(d);

ReportSection _unavailable(String title) => ReportSection(title, [
      const ReportText('This could not be read from the server just now, so nothing is reported here. Try again.', muted: true),
    ]);

/// Outstanding exploited CVEs: how many, how old, and when they reach zero. The CVE list is a separate choice.
ReportSection _exposureSection(ExposureReport? r, bool listCves) {
  const title = 'Outstanding exploited vulnerabilities';
  if (r == null) return _unavailable(title);
  final rows = r.rows.take(reportDetailLimit).toList();

  return ReportSection(title, [
    ReportStats([
      ('${r.cvesOpen}', 'exploited CVEs open'),
      ('${r.devicesOpen}', 'devices affected'),
      ('${r.devicesPastTarget}', 'devices past the 48-hour target'),
    ]),
    ReportText(
      'Oldest listed by CISA: ${_day(r.oldestListedUtc, 'none')}. Newest: ${_day(r.newestListedUtc, 'none')}. '
      'First seen on a device here: ${_day(r.oldestFirstSeenUtc, 'none recorded')} to ${_day(r.newestFirstSeenUtc, 'none recorded')}.',
    ),
    ReportText(
      r.zeroByUtc == null
          ? 'Estimated date to reach zero: none. ${r.zeroByNote}'
          : 'Estimated date to reach zero: ${_day(r.zeroByUtc, 'none')}. ${r.zeroByNote}',
    ),
    if (r.ageBands.isNotEmpty) ReportBars('Open CVEs by age', [for (final b in r.ageBands) (b.label, b.count.toDouble())]),
    if (r.severityBands.isNotEmpty) ReportBars('Open CVEs by severity', [for (final b in r.severityBands) (b.label, b.count.toDouble())]),
    if (listCves && rows.isNotEmpty)
      ReportTable(
        const ['CVE', 'Severity', 'CVSS', 'Listed by CISA', 'Devices'],
        [
          for (final x in rows) [x.cveId, x.severity, x.cvssScore?.toStringAsFixed(1) ?? '—', _day(x.listedUtc), '${x.devices}'],
        ],
        weights: const [2, 1.2, 0.8, 1.6, 0.8],
      ),
    if (listCves && r.rows.length > rows.length)
      ReportText('Showing ${rows.length} of ${r.rows.length} CVEs.', muted: true),
  ]);
}

/// Who answers for each exploited CVE. Counts by default; the names, dates and controls only when chosen, and never in a
/// customer's copy ([buildAutonomyReport] passes `internal && ...`).
ReportSection _ownershipSection(ExposureReport? r, bool detail) {
  const title = 'Who answers for each exploited CVE';
  if (r == null) return _unavailable(title);
  final rows = r.rows.take(reportDetailLimit).toList();

  return ReportSection(title, [
    ReportStats([
      ('${r.cvesOpen - r.cvesWithoutOwner}', 'with an owner'),
      ('${r.cvesWithoutOwner}', 'without an owner'),
      ('${r.cvesPastTarget}', 'past their target date'),
    ]),
    if (detail && rows.isNotEmpty)
      ReportTable(
        const ['CVE', 'Owner', 'Target date', 'Protection until fixed'],
        [
          for (final x in rows) [x.cveId, x.owner ?? 'not set', _calendarDay(x.targetDate), x.interimControl ?? 'not set'],
        ],
        weights: const [2, 2, 1.5, 5],
      ),
    if (detail && r.rows.length > rows.length) ReportText('Showing ${rows.length} of ${r.rows.length} CVEs.', muted: true),
  ]);
}

/// Operating systems the vendor still fixes. Counts by default; one line per release only when chosen.
ReportSection _osSupportSection(EndOfLifeReport? r, bool listRows) {
  const title = 'Operating system support';
  if (r == null) return _unavailable(title);
  final rows = r.rows.take(reportDetailLimit).toList();

  return ReportSection(title, [
    ReportStats([
      ('${r.devicesChecked}', 'devices checked'),
      ('${r.devicesEndOfLife}', 'support ended'),
      ('${r.devicesEndingSoon}', 'ends within 90 days'),
      ('${r.devicesUnknown}', 'unknown'),
    ]),
    ReportText(r.sourceNote, muted: true),
    if (listRows && rows.isNotEmpty)
      ReportTable(
        const ['Operating system', 'Devices', 'Support', 'Ends'],
        [
          for (final x in rows)
            [
              x.operatingSystem,
              '${x.devices}',
              switch (x.status) {
                'EndOfLife' => 'Ended',
                'EndsSoon' => 'Ends soon',
                'Supported' => 'Supported',
                _ => 'Unknown',
              },
              x.status == 'Unknown' ? '—' : _day(x.endOfLife, 'none published'),
            ],
        ],
        weights: const [4, 1, 1.5, 1.5],
      ),
    if (listRows && r.rows.length > rows.length) ReportText('Showing ${rows.length} of ${r.rows.length} releases.', muted: true),
  ]);
}

/// The KEV backlog: devices with an exploited (CISA KEV) CVE still open, today's split and the days recorded so far.
/// Pure, so it is tested without a screen. Null, or a backlog the server could not give, says so and reports nothing.
ReportSection kevSection(KevBacklog? kev, {int? assessed, int? notAssessed, DateTime? asOf}) {
  const title = 'KEV backlog';
  final today = kev?.today;
  if (kev == null || today == null) return _unavailable(title);
  // Only days assessed the same way are compared, so a drop in coverage never draws as a drop in exposure.
  final points = kev.trendPoints;
  final low = assessed != null && notAssessed != null && notAssessed > assessed;
  return ReportSection(title, [
    if (asOf != null) ReportText(_asOf(asOf), muted: true),
    const ReportText(
      'Devices with an exploited (CISA Known Exploited Vulnerabilities) CVE still open. A device is overdue when one has '
      'been open for more than 48 hours since Kintsugi first detected it.',
      muted: true,
    ),
    ReportStats([
      ('${today.withinTarget}', 'within target'),
      ('${today.overdue}', 'overdue'),
      ('${today.dueWithin24Hours}', 'due within 24 hours'),
      ('${today.overdueNotSeen7Days}', 'overdue, not seen in 7+ days'),
    ]),
    if (points.length >= 2)
      ReportArea(
        'Devices with an open KEV, per day',
        [for (final p in points) DateFormat('d MMM').format(p.dateUtc)],
        [for (final p in points) p.overdue.toDouble()],
        [for (final p in points) p.withinTarget.toDouble()],
        lowerLabel: 'overdue',
        upperLabel: 'within target',
      )
    else if (kev.currentCoverage?.partial == true)
      const ReportText(
        'The daily chart is left out: not every device could be assessed, so the days cannot be compared.',
        muted: true,
      )
    else
      ReportText(
        'Recording started on ${DateFormat('d MMM yyyy').format(today.dateUtc)}. The chart fills in one day at a time, and '
        'nothing before that is estimated.',
        muted: true,
      ),
    if (today.topCveId != null) ReportText('On the most devices: ${today.topCveId} (${today.topCveDevices} devices).'),
    if (low)
      ReportText(
        'Only $assessed of ${assessed + notAssessed} applications and operating systems have been assessed, so these '
        'counts are a floor, not the fleet\'s backlog.',
        bold: true,
      ),
  ]);
}

/// The most exposed applications and devices. Applications are named; a device is named only when [names] is true,
/// otherwise it is "Device A", "Device B" and so on, so a customer's copy never carries a hostname.
ReportSection mostExposedSection(List<ExposedApplication>? apps, List<ExposedDevice>? devices, {required bool names, DateTime? asOf}) {
  const title = 'Most exposed';
  if (apps == null && devices == null) return _unavailable(title);
  const shown = 10;
  final topApps = apps?.take(shown).toList() ?? const <ExposedApplication>[];
  final topDevices = devices?.take(shown).toList() ?? const <ExposedDevice>[];
  return ReportSection(title, [
    if (asOf != null) ReportText(_asOf(asOf), muted: true),
    const ReportText('The applications and devices with the most open CVEs.', muted: true),
    if (topApps.isNotEmpty)
      ReportBars('Applications, open CVEs', [for (final a in topApps) (a.applicationName, a.cveCount.toDouble())], unit: ' CVEs'),
    if (topDevices.isNotEmpty)
      ReportBars(
        'Devices, open exploited CVEs',
        [
          for (var i = 0; i < topDevices.length; i++)
            (names ? topDevices[i].hostname : 'Device ${String.fromCharCode(65 + i)}', topDevices[i].exploitedCveCount.toDouble()),
        ],
        unit: ' CVEs',
      ),
    if (topDevices.isNotEmpty && !names) const ReportText('Devices are not named in this report.', muted: true),
    if (topApps.isEmpty && topDevices.isEmpty) const ReportText('Nothing with an open CVE was found among what has been assessed.', muted: true),
  ]);
}

/// The longest question and answer the report prints. A longer answer cannot be split across pages, so the PDF would not build.
const policyQuestionLimit = 300;
const policyAnswerLimit = 1500;

String _capped(String text, int limit) => text.length <= limit ? text : '${text.substring(0, limit - 1).trimRight()}…';

/// How far in a question under a topic is set, in points.
const policyIndent = 18.0;

/// The number printed before each item, empty for an item that is left out (no question). A topic and a question that is
/// before any topic are numbered 1, 2, 3; a question after a topic is numbered under it, 1.1, 1.2. The Report tab and the
/// report both read it, so what is typed and what is printed agree.
List<String> policyNumbers(List<PolicyItem> items) {
  final numbers = <String>[];
  var top = 0, sub = 0, inTopic = false;
  for (final i in items) {
    if (i.question.trim().isEmpty) {
      numbers.add('');
    } else if (i.topic) {
      top++;
      sub = 0;
      inTopic = true;
      numbers.add('$top.');
    } else if (inTopic) {
      numbers.add('$top.${++sub}');
    } else {
      numbers.add('${++top}.');
    }
  }
  return numbers;
}

/// The security policy section: each item with a question is numbered, in bold, with its answer under it. A topic has
/// no answer.
ReportSection policySection(List<PolicyItem> items) {
  final numbers = policyNumbers(items);
  return ReportSection('Security policy and procedures', [
    for (var k = 0; k < items.length; k++)
      if (numbers[k].isNotEmpty) ...[
        // A number that does not end in a dot (5.1) is under a topic: set it, and its answer, in from the heading.
        ReportText('${numbers[k]} ${_capped(items[k].question.trim(), policyQuestionLimit)}', bold: true, indent: numbers[k].endsWith('.') ? 0 : policyIndent),
        if (!items[k].topic && items[k].answer.trim().isNotEmpty) ReportText(_capped(items[k].answer.trim(), policyAnswerLimit), indent: numbers[k].endsWith('.') ? 0 : policyIndent),
      ],
  ]);
}
