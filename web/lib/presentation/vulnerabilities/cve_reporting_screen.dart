import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/platform/page_navigator.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../core/network/api_exception.dart';
import '../../domain/entities/autonomy.dart';
import '../../domain/entities/exposed_application.dart';
import '../../domain/usecases/autonomy_usecases.dart';
import 'affected_tables.dart';
import 'cve_remediation_panel.dart';
import 'cve_statement.dart';
import '../../domain/entities/vulnerability.dart';
import '../../domain/usecases/vulnerability_usecases.dart';
import 'cve_impact_card.dart';
import 'finding_in_words.dart';
import 'kev_coverage_dialog.dart';
import 'kev_coverage_notice.dart';
import 'recent_cves_panel.dart';
import 'vulnerabilities_bloc.dart';
import 'vulnerability_sources.dart';

/// Which published CVEs affect the versions this fleet has installed.
///
/// The screen leads with the exploited set and shows the total as a number, which is the whole
/// editorial decision here: one out-of-date browser matched 631 CVEs against the live NVD API and
/// exactly one of them was in CISA's exploited catalogue. A list of 631 reads as noise and gets
/// ignored; the one is a thing somebody does something about this week.
///
/// It also states its own coverage. An application with no confirmed CPE has not been assessed at
/// all, and a screen that listed only what it managed to match would read as a clean bill of
/// health — the same failure the Vanta screen refuses by naming the eleven resource types it does
/// not sync. What it cannot see is fixed next door, on CVE Mapping — so every sentence here that
/// names a gap names that screen rather than pointing at something below it.
class CveReportingScreen extends StatelessWidget {
  const CveReportingScreen({super.key, this.initialQuery = const VulnerabilityQuery(), this.initialView});

  /// `applications` or `devices` opens that tab, from a link such as Remediation's; anything else opens the CVE list.
  final String? initialView;

  /// What the list opens on, from a link such as the Autonomy page's CVE ring.
  final VulnerabilityQuery initialQuery;

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => VulnerabilitiesBloc(
          getOverview: locator<GetVulnerabilityOverview>(),
          markNotAffected: locator<MarkCveNotAffected>(),
          removeNotAffected: locator<RemoveCveNotAffected>(),
          getRemediation: locator<GetCveRemediation>(),
          patchCveNow: locator<PatchCveNow>(),
          initialQuery: initialQuery,
        )
          ..add(const VulnerabilitiesRequested()),
        child: _VulnerabilitiesView(initialView: initialView),
      );
}

/// What the table under the tabs shows: the CVEs themselves, what was listed lately, or who they hit.
enum _View { cves, applications, devices, recent }

/// The most devices the Devices affected tab lists: the server's own limit.
const _devicesListed = 500;

class _VulnerabilitiesView extends StatefulWidget {
  const _VulnerabilitiesView({this.initialView});

  final String? initialView;

  @override
  State<_VulnerabilitiesView> createState() => _VulnerabilitiesViewState();
}

class _VulnerabilitiesViewState extends State<_VulnerabilitiesView> {
  // "Recently listed" is a view over a different list, kept here rather than in the bloc: the bloc's query (filters,
  // sort, page) means nothing to it.
  late _View _view = switch (widget.initialView) {
    'applications' => _View.applications,
    'devices' => _View.devices,
    'recent' => _View.recent,
    _ => _View.cves,
  };

  // Null until loaded, and again if the load failed: the tab then shows no number rather than 0.
  List<ExposedApplication>? _applications;
  MostExposedDevices? _devices;
  Timer? _devicesExpiry;
  bool _devicesUnavailable = false;
  final _card = GlobalKey<CveImpactCardState>();

  @override
  void initState() {
    super.initState();
    _loadAffected();
    _loadDevices();
  }

  @override
  void dispose() {
    _devicesExpiry?.cancel();
    super.dispose();
  }

  Future<void> _loadAffected() async {
    // Registered or not, like the Autonomy cards: a test that pumps this page alone gets no tabs' numbers.
    if (locator.isRegistered<GetExposedApplications>()) {
      try {
        final apps = await locator<GetExposedApplications>()();
        if (mounted) setState(() => _applications = apps);
      } on ApiException {
        if (mounted) setState(() => _applications = null);
      }
    }
  }

  Future<void> _loadDevices() async {
    if (!locator.isRegistered<GetMostExposedDevices>()) return;
    try {
      final devices = await locator<GetMostExposedDevices>()(take: _devicesListed);
      if (!mounted) return;
      final remaining = devices.validUntilUtc.difference(DateTime.now().toUtc());
      if (remaining <= Duration.zero) throw const ApiException('Expired KEV assessment.');
      setState(() {
        _devices = devices;
        _devicesUnavailable = false;
      });
      _devicesExpiry = Timer(remaining, () {
        setState(() => _devices = null);
        _loadDevices();
      });
    } on ApiException {
      if (!mounted) return;
      setState(() {
        _devices = null;
        _devicesUnavailable = true;
      });
      _devicesExpiry = Timer(const Duration(minutes: 1), _loadDevices);
    }
  }

  @override
  Widget build(BuildContext context) => BlocBuilder<VulnerabilitiesBloc, VulnerabilitiesState>(
        builder: (context, state) {
          final overview = state.overview;

          return PageScaffold(
            title: 'CVE Reporting',
            subtitle: 'Published CVEs affecting the versions this fleet has installed, matched by '
                'the National Vulnerability Database and flagged where CISA lists them as actively '
                'exploited in the wild.',
            children: [
              if (state.error != null) AlertBox.error(state.error!),
              CveImpactCard(key: _card),
              const SizedBox(height: 20),
              if (overview != null) ...[
                _SummaryPanel(overview: overview),
                const SizedBox(height: 12),
                VulnerabilitySources(summary: overview.summary),
                const SizedBox(height: 20),
                _CoverageNotice(summary: overview.summary),
                _FilterBar(
                  view: _view,
                  onView: (view) => setState(() => _view = view),
                  applicationCount: _applications?.length,
                  deviceCount: overview.kevAvailable ? _devices?.totalDevices : null,
                  knownExploitedOnly: state.knownExploitedOnly,
                  totalCveCount: overview.summary.totalCveCount,
                  knownExploitedCount: overview.kevAvailable ? overview.summary.knownExploitedCount : null,
                ),
                const SizedBox(height: 12),
                if (_view == _View.recent)
                  RecentCvesPanel(onOpen: (id) => _card.currentState?.openFor(id))
                else if (_view == _View.applications)
                  _applications == null
                      ? const EmptyPanel('Loading…')
                      : AffectedApplicationsTable(applications: _applications!)
                else if (_view == _View.devices)
                  !overview.kevAvailable || _devicesUnavailable
                      ? const EmptyPanel('Waiting for a current Kintsugi KEV assessment.')
                      : _devices == null
                          ? const EmptyPanel('Loading…')
                          : AffectedDevicesTable(devices: _devices!.devices, total: _devices!.totalDevices, coverage: overview.coverage)
                else if (state.loading)
                  const Padding(padding: EdgeInsets.all(24), child: LinearProgressIndicator())
                else if (state.knownExploitedOnly && !overview.kevAvailable)
                  const EmptyPanel('Waiting for a current Kintsugi KEV assessment.')
                // A fleet with nothing assessed has no table to show. Anything else keeps one,
                // empty or not: the filters and the Clear Filters button live in its toolbar, and
                // replacing the table with a panel that says "clear them from the toolbar" takes
                // away the only control that would.
                else if (!overview.summary.hasAnyCoverage && overview.findings.isEmpty &&
                    (!state.knownExploitedOnly || overview.coverage == null))
                  const EmptyPanel('Nothing has been assessed yet. Confirm what an application is '
                      'on the CVE Mapping screen, and the next run will check it.')
                else ...[
                  _FindingsTable(findings: overview.findings, state: state),
                  _Paginator(overview: overview),
                ],
                if (_view != _View.recent && overview.notAffected.isNotEmpty) _NotAffectedList(decisions: overview.notAffected),
              ] else if (state.loading)
                const Padding(padding: EdgeInsets.all(24), child: LinearProgressIndicator()),
            ],
          );
        },
      );
}

/// What an empty table means, which is three quite different things.
///
/// Nothing assessed, nothing found, and nothing *matching the filters* are not interchangeable.
/// The first is handled above, because it is the one case with no table at all; these two are
/// rows inside the table, so the toolbar the third one points at is still on screen. Reporting
/// any of them as another is the clean-bill-of-health failure this screen is built to refuse.
String _emptyRowMessage(VulnerabilityQuery query, VulnerabilityOverview? overview) {
  final summary = overview?.summary;
  if (query.hasFilters) {
    return 'No CVE matches these filters. Clear them from the toolbar above to see the rest.';
  }

  // Never downloaded: nothing can be flagged, so an empty exploited list is not an answer at all.
  if (summary != null && query.knownExploitedOnly && !summary.kevCatalogueLoaded) {
    return 'CISA’s catalogue hasn’t loaded yet, so nothing can be flagged as exploited.';
  }

  final coverage = overview?.coverage;
  if (query.knownExploitedOnly && coverage != null) {
    return noKevDetections(coverage);
  }

  // Part of the fleet has not been assessed, so "nothing found" says less than it seems to.
  if (summary != null && summary.hasUnassessed) {
    final total = summary.confirmedSubjectCount + summary.unmappedSubjectCount;
    return 'None found among what has been assessed: only ${summary.confirmedSubjectCount} of $total '
        'applications and operating systems. The rest have not been checked, so this does not mean '
        'the fleet is clean.';
  }

  return query.knownExploitedOnly
      ? noKevDetections(null)
      : 'No published CVE matches the assessed versions.';
}

/// The header numbers. Exploited first and largest, because it is the only one that is a list of
/// work rather than a measurement.
class _SummaryPanel extends StatelessWidget {
  const _SummaryPanel({required this.overview});

  final VulnerabilityOverview overview;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final summary = overview.summary;
    final detected = overview.kevAvailable ? summary.knownExploitedCount : null;
    final complete = overview.coverage?.partial == false && summary.kevCatalogueLoaded;

    return KintsugiPanel(
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Wrap(
              spacing: 40,
              runSpacing: 20,
              crossAxisAlignment: WrapCrossAlignment.start,
              children: [
                _Stat(
                  value: detected == null ? '—' : '$detected',
                  label: 'Known exploited',
                  semanticsLabel: detected == null
                      ? 'Known exploited CVEs unavailable'
                      : '$detected known exploited CVEs detected. ${kevCoverageLabel(overview.coverage)}.',
                  hint: summary.kevRefreshedUtc == null
                      ? 'CISA’s catalogue has not loaded yet'
                      : 'CVEs on CISA’s exploited list (catalogue '
                            '${summary.kevCatalogVersion ?? 'version unknown'}, refreshed '
                            '${DateFormat('yyyy-MM-dd').format(summary.kevRefreshedUtc!.toLocal())})',
                  color: switch (detected) {
                    null => palette.amber,
                    > 0 => palette.red,
                    _ => complete ? palette.green : palette.amber,
                  },
                ),
                _Stat(
                  value: '${summary.totalCveCount}',
                  label: 'CVEs matched',
                  hint: 'Across every assessed product and version',
                ),
                _Stat(
                  value: '${summary.affectedHostCount}',
                  label: 'Hosts affected',
                  hint: 'Distinct machines running at least one affected version',
                ),
                _Stat(
                  value: '${summary.confirmedSubjectCount}',
                  label: 'Assessed',
                  hint: 'Applications and operating systems with a confirmed CPE',
                ),
                _Stat(
                  value: '${summary.assessedPackageCount}',
                  label: 'OS packages assessed',
                  hint: 'Linux distribution packages, matched against their own distribution’s advisories',
                ),
                _Stat(
                  value: '${summary.unmappedSubjectCount}',
                  label: 'Not assessed',
                  hint: 'No CPE confirmed, so NVD has never been asked about these',
                  color: summary.unmappedSubjectCount > 0 ? palette.amber : null,
                ),
              ],
            ),
            const Divider(height: 24),
            LayoutBuilder(
              builder: (context, box) {
                final notice = KevCoverageNotice(
                  key: const Key('overview-kev-coverage'),
                  coverage: overview.coverage,
                  available: overview.kevAvailable,
                );
                final review = SecondaryButton(
                  label: 'Review coverage gaps',
                  onPressed: () => showKevCoverageReview(context),
                );
                if (box.maxWidth < 780) {
                  return Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [notice, const SizedBox(height: 10), review],
                  );
                }
                return Row(children: [Expanded(child: notice), const SizedBox(width: 16), review]);
              },
            ),
          ],
        ),
      ),
    );
  }
}

class _Stat extends StatelessWidget {
  const _Stat({required this.value, required this.label, required this.hint, this.color, this.semanticsLabel});

  final String value;
  final String label;
  final String hint;
  final Color? color;
  final String? semanticsLabel;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);

    return ConstrainedBox(
      constraints: const BoxConstraints(maxWidth: 220),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        mainAxisSize: MainAxisSize.min,
        children: [
          Text(
            value,
            semanticsLabel: semanticsLabel,
            style: theme.textTheme.headlineLarge?.copyWith(color: color ?? context.palette.text),
          ),
          const SizedBox(height: 2),
          Text(label, style: theme.textTheme.bodyMedium),
          const SizedBox(height: 2),
          HintText(hint),
        ],
      ),
    );
  }
}

/// What this screen cannot see. Rendered as its own notice rather than folded into a footnote,
/// because missing coverage is the one thing a vulnerability screen must not be quiet about.
class _CoverageNotice extends StatelessWidget {
  const _CoverageNotice({required this.summary});

  final VulnerabilitySummary summary;

  @override
  Widget build(BuildContext context) {
    final parts = <String>[
      if (summary.kevRefreshedUtc == null)
        'The CISA exploited-vulnerability catalogue has not been loaded yet, so no CVE can be '
            'flagged as exploited. It loads at the start of an assessment run.',
      if (summary.unmappedSubjectCount > 0)
        '${summary.unmappedSubjectCount} application(s) or operating system(s) have no confirmed '
            'CPE, so nothing has been assessed for them — confirm what they are on the CVE '
            'Mapping screen.',
      if (summary.unassessableHostCount > 0)
        '${summary.unassessableHostCount} host(s) run an agent that does not report enough to '
            'assess their operating system — upgrade the agent on those hosts.',
      if (summary.assessmentsPending > 0)
        '${summary.assessmentsPending} installed version(s) are still queued to be checked.',
    ];

    if (parts.isEmpty) {
      return const SizedBox.shrink();
    }

    return Padding(
      padding: const EdgeInsets.only(bottom: 16),
      // Info rather than error: missing coverage is a gap to close, not a failure, and rendering
      // it in red beside a genuinely exploited CVE would flatten the difference.
      child: AlertBox.info(parts.join(' ')),
    );
  }
}

class _FilterBar extends StatelessWidget {
  const _FilterBar({
    required this.view,
    required this.onView,
    required this.applicationCount,
    required this.deviceCount,
    required this.knownExploitedOnly,
    required this.totalCveCount,
    required this.knownExploitedCount,
  });

  final _View view;
  final void Function(_View) onView;
  final int? applicationCount;
  final int? deviceCount;
  final bool knownExploitedOnly;
  final int totalCveCount;
  final int? knownExploitedCount;

  @override
  Widget build(BuildContext context) => LayoutBuilder(
    builder: (context, box) =>
        // These two numbers count every match in the fleet and know nothing about the header
        // filters, which is why the paginator below says "matching" and this does not: with a
        // Platform filter on, this can honestly read 847 above a page of 31.
        SegmentedButton<String>(
          direction: box.maxWidth < 850 ? Axis.vertical : Axis.horizontal,
          segments: [
            ButtonSegment(
              value: 'exploited',
              label: Text(
                knownExploitedCount == null
                    ? 'Known exploited (unavailable)'
                    : 'Known exploited ($knownExploitedCount detected)',
              ),
            ),
            ButtonSegment(value: 'all', label: Text('All matched CVEs ($totalCveCount)')),
            const ButtonSegment(value: 'recent', label: Text('Recently listed')),
            ButtonSegment(
              value: 'applications',
              label: Text('Applications affected${applicationCount == null ? '' : ' ($applicationCount)'}'),
            ),
            ButtonSegment(
              value: 'devices',
              label: Text('Devices affected${deviceCount == null ? '' : ' ($deviceCount detected)'}'),
            ),
          ],
          selected: {
            switch (view) {
              _View.applications => 'applications',
              _View.devices => 'devices',
              _View.recent => 'recent',
              _View.cves => knownExploitedOnly ? 'exploited' : 'all',
            },
          },
          showSelectedIcon: false,
          onSelectionChanged: (selection) {
            final value = selection.first;
            onView(switch (value) {
              'applications' => _View.applications,
              'devices' => _View.devices,
              'recent' => _View.recent,
              _ => _View.cves,
            });
            if (value == 'exploited' || value == 'all') {
              context.read<VulnerabilitiesBloc>().add(VulnerabilitiesFilterChanged(value == 'exploited'));
            }
          },
        ),
  );
}

/// Which page of the matching findings is on screen, and how to reach the others.
///
/// It says "matching" deliberately. The count beside it is the filtered total, which is not the
/// segmented button's total above — that one counts every match in the fleet — and two unlabelled
/// numbers disagreeing on one screen is worse than either of them being absent.
class _Paginator extends StatelessWidget {
  const _Paginator({required this.overview});

  final VulnerabilityOverview overview;

  @override
  Widget build(BuildContext context) {
    if (overview.pageCount <= 1) {
      return const SizedBox.shrink();
    }

    final bloc = context.read<VulnerabilitiesBloc>();

    return Padding(
      padding: const EdgeInsets.only(top: 12),
      child: Wrap(
        spacing: 12,
        runSpacing: 8,
        crossAxisAlignment: WrapCrossAlignment.center,
        children: [
          HintText('Showing ${overview.firstRowNumber}–${overview.lastRowNumber} '
              'of ${overview.filteredCount} matching'),
          SecondaryButton(
            label: 'Previous',
            // Null rather than hidden at the ends: a control that vanishes moves the one beside
            // it under the pointer that was about to press it.
            onPressed: overview.page == 0
                ? null
                : () => bloc.add(VulnerabilitiesPageChanged(overview.page - 1)),
          ),
          HintText('Page ${overview.page + 1} of ${overview.pageCount}'),
          SecondaryButton(
            label: 'Next',
            onPressed: overview.page >= overview.pageCount - 1
                ? null
                : () => bloc.add(VulnerabilitiesPageChanged(overview.page + 1)),
          ),
        ],
      ),
    );
  }
}

/// The table. Every header control here sends a request rather than filtering what has already
/// arrived, because the page is cut on the server after the filter and the sort — see
/// `VulnerabilityQuery`. Sorting a page in the browser would order the page and not the set,
/// which is how "the least-installed of the hundred highest-scoring" ends up reading as the
/// fleet's least-installed.
class _FindingsTable extends StatelessWidget {
  const _FindingsTable({required this.findings, required this.state});

  final List<VulnerabilityFinding> findings;
  final VulnerabilitiesState state;

  @override
  Widget build(BuildContext context) {
    final bloc = context.read<VulnerabilitiesBloc>();
    final query = state.query;

    return KintsugiTable(
      minWidth: 1400,
      sort: query.sortKey == null
          ? null
          : TableSort(query.sortKey!, ascending: query.sortAscending),
      onSort: (key) => bloc.add(VulnerabilitiesSortChanged(key)),
      toolbar: Row(
        children: [
          const Expanded(child: HintText('Search, filter and sort from the column headers below.')),
          if (query.hasFilters)
            SecondaryButton(
              label: 'Clear Filters',
              onPressed: () => bloc.add(const VulnerabilitiesFiltersCleared()),
            ),
        ],
      ),
      columns: [
        TableColumnSpec(
          label: 'CVE',
          width: const FixedColumnWidth(180),
          sortKey: VulnerabilitySortKey.cve,
          filter: SearchField(
            value: query.cveSearch,
            hintText: 'CVE-2024-…',
            // Through the bloc's own debounce rather than as an event: each of these runs on the
            // server, so a keystroke is a round trip unless they are collapsed first.
            onChanged: (value) => bloc.searchChanged(cveSearch: value),
          ),
        ),
        TableColumnSpec(
          label: 'Severity',
          width: const FixedColumnWidth(165),
          // The band, not the number beside it. The two orders differ — a v2 HIGH and a v3 HIGH
          // do not begin at the same figure — and a column that sorts by something other than
          // what it shows is unreadable.
          sortKey: VulnerabilitySortKey.severity,
          filter: KintsugiDropdown<String>(
            value: query.severity,
            items: const [VulnerabilityQuery.anyValue, ...vulnerabilitySeverities],
            labelOf: (value) => value == VulnerabilityQuery.anyValue ? 'Any severity' : value,
            onChanged: (value) => bloc.add(VulnerabilitiesHeaderFilterChanged(severity: value)),
          ),
        ),
        TableColumnSpec(
          label: 'Score',
          width: const FixedColumnWidth(165),
          sortKey: VulnerabilitySortKey.score,
          // A floor rather than the band boundaries under another name: beside a Severity filter,
          // the question this one answers is "everything at 7 and above", which is not the same
          // set as "the ones labelled HIGH".
          filter: KintsugiDropdown<String>(
            value: query.minScore,
            items: const [VulnerabilityQuery.anyValue, ...vulnerabilityScoreFloors],
            labelOf: (value) =>
                value == VulnerabilityQuery.anyValue ? 'Any score' : '$value and above',
            onChanged: (value) => bloc.add(VulnerabilitiesHeaderFilterChanged(minScore: value)),
          ),
        ),
        // Measured rather than guessed: the cell is a chip, which cannot be made narrower than
        // its one word, and the table's own floor only covers the header label above it. At a
        // hand-set 120 this was under two pixels short and rendered "EXPLOITE" over "D".
        TableColumnSpec(
          label: 'Exploited',
          width: TableColumnSpec.forContent(StatusChip.widthFor(context, 'Exploited')),
          sortKey: VulnerabilitySortKey.exploited,
        ),
        TableColumnSpec(
          label: 'Platform',
          width: const FixedColumnWidth(175),
          filter: KintsugiDropdown<String>(
            value: query.platform,
            items: const [VulnerabilityQuery.anyValue, ...vulnerabilityPlatforms],
            labelOf: (value) => value == VulnerabilityQuery.anyValue ? 'Any platform' : value,
            onChanged: (value) => bloc.add(VulnerabilitiesHeaderFilterChanged(platform: value)),
          ),
        ),
        TableColumnSpec(
          label: 'Affects',
          width: const FlexColumnWidth(2),
          filter: SearchField(
            value: query.subjectSearch,
            hintText: 'Product or version...',
            onChanged: (value) => bloc.searchChanged(subjectSearch: value),
          ),
        ),
        const TableColumnSpec(
          label: 'Installs',
          width: FixedColumnWidth(105),
          alignRight: true,
          sortKey: VulnerabilitySortKey.installs,
        ),
        // The expander, at the end of the row. Its own column rather than an icon tucked into
        // Installs, so the control sits in one predictable place down the whole table.
        const TableColumnSpec(label: 'Details', width: FixedColumnWidth(95)),
      ],
      rows: [
        if (findings.isEmpty)
          KintsugiTableRow(
            key: const ValueKey('no-matches'),
            // Placed under Affects rather than left to fall into cell zero: a short cell list is
            // padded out with blanks, so the first column gets it — and CVE is 190px, which
            // wraps a sentence into four lines beside five empty columns.
            cells: [
              const SizedBox.shrink(),
              const SizedBox.shrink(),
              const SizedBox.shrink(),
              const SizedBox.shrink(),
              const SizedBox.shrink(),
              HintText(_emptyRowMessage(query, state.overview)),
            ],
          ),
        for (final finding in findings)
          KintsugiTableRow(
            key: ValueKey(finding.cveId),
            cells: [
              LinkText(label: finding.cveId, onTap: () => _openExternal(finding.nvdUrl)),
              _SeverityCell(finding: finding),
              _ScoreCell(finding: finding),
              if (finding.knownExploited)
                const StatusChip('Exploited', statusKey: 'exploited')
              else
                const NoValue(),
              _PlatformCell(platforms: finding.platforms),
              _AffectsCell(subjects: finding.affectedSubjects),
              CountBadge(finding.hostCount, alert: finding.knownExploited),
              IconActionButton(
                icon: state.expandedCveId == finding.cveId
                    ? Icons.expand_less
                    : Icons.expand_more,
                tooltip: 'CVE detail',
                onPressed: () =>
                    bloc.add(VulnerabilitiesRowExpansionToggled(finding.cveId)),
              ),
            ],
            // Collapsed until asked for. A hundred rows each carrying an advisory, a vector and
            // a per-subject breakdown is not a page anybody reads — the table is for finding the
            // row, and the panel is for the one row that turned out to matter.
            expanded: state.expandedCveId == finding.cveId
                ? _FindingDetail(finding: finding)
                : null,
          ),
      ],
    );
  }
}

/// Which operating system families this CVE actually reaches in this fleet.
///
/// A list rather than a value, because one is the exception: an OpenSSL flaw arrives as a
/// Homebrew install on the laptops and a distribution package on the servers, and a column
/// showing only the first would send somebody to patch half the estate. "Unknown" is shown like
/// any other platform — a host whose reported operating system nothing recognises is exposed
/// just the same, and quietly omitting it is the failure this screen exists to refuse.
class _PlatformCell extends StatelessWidget {
  const _PlatformCell({required this.platforms});

  final List<String> platforms;

  @override
  Widget build(BuildContext context) {
    if (platforms.isEmpty) {
      return const NoValue();
    }

    return Wrap(
      spacing: 6,
      runSpacing: 4,
      children: [
        for (final platform in platforms)
          StatusChip(
            platform,
            statusKey: platform == 'Unknown' ? 'unknown' : '_accent',
          ),
      ],
    );
  }
}

/// Opens somebody else's page in a new tab. Through [PageNavigator] rather than `package:web`
/// directly, because the browser implementation is deliberately the only file in this app that
/// imports it.
void _openExternal(String url) => locator<PageNavigator>().openInNewTab(url);

/// Whether this finding can be ranked at all.
///
/// Either half missing means it cannot: a band with no number behind it is not something the
/// table can order, and the Severity filter's "Unscored" option matches on exactly this, so the
/// cells and the filter cannot come to disagree about which rows are which.
bool _isUnscored(VulnerabilityFinding finding) =>
    finding.cvssSeverity == null || finding.cvssBaseScore == null;

class _SeverityCell extends StatelessWidget {
  const _SeverityCell({required this.finding});

  final VulnerabilityFinding finding;

  @override
  Widget build(BuildContext context) {
    if (_isUnscored(finding)) {
      // Common for recent CVEs, and said rather than shown as a zero — an unscored critical and a
      // genuinely harmless one would otherwise look identical.
      return const HintText('Unscored');
    }

    final severity = finding.cvssSeverity!;
    return StatusChip(severity, statusKey: 'cve-${severity.toLowerCase()}');
  }
}

/// The number behind the band, in its own column so it can be sorted and filtered on its own
/// terms — "at least 7" is a different question from "labelled HIGH", and on a fleet spanning
/// CVSS revisions the two sets genuinely differ.
class _ScoreCell extends StatelessWidget {
  const _ScoreCell({required this.finding});

  final VulnerabilityFinding finding;

  @override
  Widget build(BuildContext context) {
    if (_isUnscored(finding)) {
      return const NoValue();
    }

    return Wrap(
      spacing: 6,
      crossAxisAlignment: WrapCrossAlignment.center,
      children: [
        Text(
          finding.cvssBaseScore!.toStringAsFixed(1),
          style: Theme.of(context).textTheme.bodyMedium,
        ),
        // Marked, not hidden. The number is exact for the vector it was computed from, but that
        // vector is the distribution's analysis rather than NVD's, and the two can differ.
        if (finding.cvssDerivedFromVector)
          const Tooltip(
            message: 'Computed from the advisory’s own CVSS vector, which is shown in full '
                'when this row is expanded. NVD has published no score for this CVE.',
            child: HintText('calculated'),
          ),
      ],
    );
  }
}

class _AffectsCell extends StatelessWidget {
  const _AffectsCell({required this.subjects});

  final List<AffectedSubject> subjects;

  @override
  Widget build(BuildContext context) {
    final shown = subjects.take(3).toList();

    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      mainAxisSize: MainAxisSize.min,
      children: [
        for (final subject in shown)
          Text(
            '${subject.displayName} ${subject.version}',
            style: Theme.of(context).textTheme.bodyMedium,
          ),
        if (subjects.length > shown.length) HintText('and ${subjects.length - shown.length} more'),
      ],
    );
  }
}

class _FindingDetail extends StatelessWidget {
  const _FindingDetail({required this.finding});

  final VulnerabilityFinding finding;

  @override
  Widget build(BuildContext context) {
    // A decision covers the currently matched versions of one confirmed product.
    final offered = <String>{};

    return Padding(
        padding: const EdgeInsets.fromLTRB(12, 12, 12, 16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            FindingInWords(finding: finding),
            const SizedBox(height: 12),
            CveRemediationPanel(cveId: finding.cveId),
            if (finding.knownExploited) ...[
              AlertBox.error(
                finding.kevShortDescription ?? 'CISA lists this vulnerability as actively exploited.',
              ),
              if (finding.kevRequiredAction != null) ...[
                const SizedBox(height: 6),
                HintText('CISA’s required action: ${finding.kevRequiredAction}'),
              ],
              if (finding.kevDueDateUtc != null) ...[
                const SizedBox(height: 6),
                Row(
                  children: [
                    const HintText('Federal remediation due '),
                    LocalTimestamp(finding.kevDueDateUtc),
                  ],
                ),
              ],
              const SizedBox(height: 12),
            ],
            if (finding.description != null) Text(finding.description!),
            if (finding.kevDateAddedUtc != null || finding.firstSeenUtc != null) ...[
              const SizedBox(height: 8),
              Wrap(
                spacing: 24,
                runSpacing: 4,
                children: [
                  if (finding.kevDateAddedUtc != null)
                    Row(mainAxisSize: MainAxisSize.min, children: [
                      const HintText('CISA listed it '),
                      LocalTimestamp(finding.kevDateAddedUtc),
                    ]),
                  if (finding.firstSeenUtc != null)
                    Row(mainAxisSize: MainAxisSize.min, children: [
                      const HintText('Kintsugi first saw it '),
                      LocalTimestamp(finding.firstSeenUtc),
                    ]),
                ],
              ),
            ],
            const SizedBox(height: 12),
            Wrap(
              spacing: 24,
              runSpacing: 6,
              children: [
                if (finding.cvssVector != null)
                  // Verbatim, and linked out rather than paraphrased into words: the vector is
                  // the precise claim, and NVD's own page is where the configuration ranges live.
                  // It is also what a derived score is checkable against.
                  CodeText('CVSS v${finding.cvssVersion ?? '?'} ${finding.cvssVector}'),
                if (finding.cvssDerivedFromVector)
                  const HintText(
                    'Score calculated from that vector — a CVSS base score is a fixed function of '
                    'its vector — because NVD has published none. The vector is the distribution’s '
                    'own analysis.',
                  ),
                LinkText(label: 'View on NVD', onTap: () => _openExternal(finding.nvdUrl)),
              ],
            ),
            const SizedBox(height: 8),
            SecondaryButton(
              label: 'Copy Statement',
              tooltip: 'Copies a plain-words answer to “are you affected?” for a vendor or customer. No computer names.',
              onPressed: () => _copyStatement(context),
            ),
            const SizedBox(height: 12),
            const SubHeadingTight('Affected'),
            for (final subject in finding.affectedSubjects)
              Padding(
                padding: const EdgeInsets.only(top: 4),
                child: Row(
                  children: [
                    StatusChip.neutral(subject.subjectKind.label),
                    const SizedBox(width: 8),
                    Text('${subject.displayName} ${subject.version}'),
                    const SizedBox(width: 8),
                    HintText('on ${subject.hostCount} host(s)'),
                    // Reporting-only observations and packages have no mapping to exclude.
                    if (subject.cpeMappingId.isNotEmpty && offered.add(subject.cpeMappingId)) ...[
                      const SizedBox(width: 12),
                      SecondaryButton(
                        label: 'Not Affected…',
                        tooltip: 'NVD matched this CVE, but it does not apply to ${subject.displayName}',
                        onPressed: () => _markNotAffected(context, subject),
                      ),
                    ],
                  ],
                ),
              ),
            // Ubuntu's own verdict (IP-1341): a "no fix" here is the vendor's decision, not a patch run that failed.
            for (final status in finding.vendorStatuses)
              Padding(
                padding: const EdgeInsets.only(top: 4),
                child: Row(
                  children: [
                    StatusChip.neutral('Ubuntu ${status.release}'),
                    const SizedBox(width: 8),
                    Flexible(
                      child: Text(
                        '${status.sourcePackage}: ${status.line}'
                        '${status.noVendorFix ? ' · no fix available from the vendor' : ''}',
                      ),
                    ),
                  ],
                ),
              ),
            // Which database answered, said once per kind rather than per row. Not decoration:
            // a distribution package's answer accounts for that distribution's backported fixes
            // and an application's does not have to, so the two claims mean different things and
            // a reader deciding what to do about one is entitled to know which they are reading.
            for (final kind in finding.affectedSubjects.map((s) => s.subjectKind).toSet()) ...[
              const SizedBox(height: 6),
              HintText('${kind.label}: ${kind.sourceLabel}'),
            ],
          ],
        ),
      );
  }

  Future<void> _copyStatement(BuildContext context) async {
    await Clipboard.setData(ClipboardData(text: cveStatement(finding)));
    if (!context.mounted) return;
    ScaffoldMessenger.maybeOf(context)
      ?..hideCurrentSnackBar()
      ..showSnackBar(
        SnackBar(
          content: Text('Copied the statement for ${finding.cveId}'),
          duration: const Duration(milliseconds: 2200),
          behavior: SnackBarBehavior.floating,
          width: 360,
        ),
      );
  }

  Future<void> _markNotAffected(BuildContext context, AffectedSubject subject) async {
    final bloc = context.read<VulnerabilitiesBloc>();
    final reason = await showDialog<String>(
      context: context,
      builder: (_) => _NotAffectedDialog(cveId: finding.cveId, product: subject.displayName),
    );
    if (reason != null) {
      bloc.add(VulnerabilitiesNotAffectedMarked(cpeMappingId: subject.cpeMappingId, cveId: finding.cveId, reason: reason));
    }
  }
}

/// Asks why, because the decision hides a CVE from every report and the reason is what the next
/// reader checks it against. Completes with the reason, or null when cancelled.
class _NotAffectedDialog extends StatefulWidget {
  const _NotAffectedDialog({required this.cveId, required this.product});

  final String cveId;
  final String product;

  @override
  State<_NotAffectedDialog> createState() => _NotAffectedDialogState();
}

class _NotAffectedDialogState extends State<_NotAffectedDialog> {
  final _reason = TextEditingController();

  @override
  void dispose() {
    _reason.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final reason = _reason.text.trim();

    return AlertDialog(
      backgroundColor: palette.surface,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(6),
        side: BorderSide(color: palette.border),
      ),
      title: Text('${widget.cveId} does not affect ${widget.product}?', style: Theme.of(context).textTheme.titleLarge),
      content: SizedBox(
        width: 480,
        child: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            HintText(
              'Exclude the versions of ${widget.product} currently matched to this CVE. '
              'A new version or a change of product requires a new review. '
              'The KEV count updates at the next refresh. Undo queues another assessment.',
            ),
            const SizedBox(height: 12),
            KintsugiTextField(
              controller: _reason,
              hintText: 'Why, e.g. NVD limits it to Acrobat 9 and 10',
              minLines: 2,
              maxLines: 4,
              onChanged: (_) => setState(() {}),
            ),
          ],
        ),
      ),
      actions: [
        SecondaryButton(label: 'Cancel', onPressed: () => Navigator.of(context).pop()),
        PrimaryButton(
          label: 'Mark Not Affected',
          onPressed: reason.isEmpty || reason.length > 1000 ? null : () => Navigator.of(context).pop(reason),
        ),
      ],
    );
  }
}

/// The decisions in force. They remove findings from every count on this page, so they are shown
/// in full beside it rather than only where they were made.
class _NotAffectedList extends StatelessWidget {
  const _NotAffectedList({required this.decisions});

  final List<CveNotAffected> decisions;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.only(top: 24),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            const SubHeadingTight('Marked not affected'),
            const HintText('Only reviewed product versions are excluded. Review older decisions that lack a version scope.'),
            for (final decision in decisions)
              Padding(
                padding: const EdgeInsets.only(top: 8),
                child: Row(
                  children: [
                    Expanded(
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Text('${decision.cveId} · ${decision.displayName}'),
                          if (decision.needsReview || decision.versions.isEmpty)
                            const HintText('Needs review. This decision has no active version scope.')
                          else
                            HintText('Excluded versions  ${decision.versions.join(', ')}'),
                          Wrap(
                            spacing: 6,
                            children: [
                              HintText('${decision.reason} (${decision.decidedBy},'),
                              LocalTimestamp(decision.decidedUtc),
                              const HintText(')'),
                            ],
                          ),
                        ],
                      ),
                    ),
                    SecondaryButton(
                      label: 'Undo',
                      onPressed: () =>
                          context.read<VulnerabilitiesBloc>().add(VulnerabilitiesNotAffectedRemoved(decision.id)),
                    ),
                  ],
                ),
              ),
          ],
        ),
      );
}
