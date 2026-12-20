import 'dart:async';

import 'package:flutter/material.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/platform/page_navigator.dart';
import '../../core/router/app_router.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/kev_coverage_gaps.dart';
import '../../domain/usecases/vulnerability_usecases.dart';

/// Fetch the full review only on demand. Its filters and pages are independent
/// of the server-paged findings on CVE Reporting.
Future<void> showKevCoverageReview(BuildContext context) =>
    showDialog<void>(context: context, builder: (_) => const _CoverageDialog());

class _CoverageDialog extends StatefulWidget {
  const _CoverageDialog();

  @override
  State<_CoverageDialog> createState() => _CoverageDialogState();
}

class _CoverageDialogState extends State<_CoverageDialog> {
  static const _pageSize = 10;
  final _scroll = ScrollController();
  Timer? _expiry;
  KevCoverageGaps? _review;
  late _GapList _managed;
  late _GapList _register;
  _GapList get _scope => _registerOnly ? _register : _managed;
  String? _error;
  bool _registerOnly = false;
  String _reason = '';
  String _search = '';
  int _page = 0;

  @override
  void initState() {
    super.initState();
    _load();
  }

  @override
  void dispose() {
    _expiry?.cancel();
    _scroll.dispose();
    super.dispose();
  }

  Future<void> _load() async {
    _expiry?.cancel();
    setState(() {
      _review = null;
      _error = null;
      _page = 0;
    });
    try {
      final review = await locator<GetKevCoverageGaps>()();
      if (!mounted) return;
      final until = review.validUntilUtc;
      final synced = review.syncedAtUtc;
      final remaining = until?.difference(DateTime.now().toUtc()) ?? Duration.zero;
      final current =
          review.available && synced != null && until != null && until.isAfter(synced) && remaining > Duration.zero;
      setState(() {
        _review = review;
        _managed = _GapList(review, registerOnly: false, current: current);
        _register = _GapList(review, registerOnly: true, current: review.registerCurrent);
        if (!_scope.reasons.contains(_reason)) _reason = '';
      });
      // The register is a separate check. Keep it usable while the managed
      // assessment ages out, but drop expired candidate CVEs even mid-review.
      if (current) {
        _expiry = Timer(
          remaining,
          () => setState(() {
            _managed = _GapList(review, registerOnly: false, current: false);
            if (!_registerOnly) _clear();
          }),
        );
      }
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    } on FormatException {
      if (mounted) setState(() => _error = 'The server returned an unreadable KEV coverage review.');
    }
  }

  void _clear() {
    _page = 0;
    _reason = '';
    _search = '';
  }

  void _turnPage(int page) {
    setState(() => _page = page);
    _scroll.jumpTo(0);
  }

  @override
  Widget build(BuildContext context) {
    final review = _review;
    return Dialog(
      constraints: const BoxConstraints(maxWidth: 960, maxHeight: 760),
      insetPadding: const EdgeInsets.all(12),
      child: Column(
        mainAxisSize: MainAxisSize.min,
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Padding(
            padding: const EdgeInsets.fromLTRB(18, 8, 8, 8),
            child: Row(
              children: [
                Expanded(
                  child: Semantics(
                    header: true,
                    namesRoute: true,
                    child: Text('KEV coverage review', style: Theme.of(context).textTheme.titleLarge),
                  ),
                ),
                if (review != null)
                  IconButton(onPressed: _load, tooltip: 'Refresh coverage review', icon: const Icon(Icons.refresh)),
                const CloseButton(),
              ],
            ),
          ),
          const Divider(),
          if (review != null)
            Flexible(child: _results(review))
          else
            Flexible(
              child: SingleChildScrollView(
                padding: const EdgeInsets.all(18),
                child: _error == null
                    ? const LinearProgressIndicator(semanticsLabel: 'Loading KEV coverage review')
                    : Semantics(
                        liveRegion: true,
                        child: AlertBox.error(
                          _error!,
                          child: SecondaryButton(label: 'Retry', onPressed: _load),
                        ),
                      ),
              ),
            ),
        ],
      ),
    );
  }

  Widget _results(KevCoverageGaps review) {
    final matches = _scope.matching(_reason, _search);
    final first = _page * _pageSize;
    final page = matches.skip(first).take(_pageSize).toList();
    return Column(
      mainAxisSize: MainAxisSize.min,
      children: [
        Flexible(
          child: Scrollbar(
            controller: _scroll,
            child: SingleChildScrollView(
              controller: _scroll,
              padding: const EdgeInsets.fromLTRB(18, 12, 18, 16),
              child: LayoutBuilder(builder: (context, box) => _body(review, page, narrow: box.maxWidth < 640)),
            ),
          ),
        ),
        if (matches.isNotEmpty) _pager(first, first + page.length, matches.length),
      ],
    );
  }

  Widget _body(KevCoverageGaps review, List<KevCoverageGap> page, {required bool narrow}) => Column(
    crossAxisAlignment: CrossAxisAlignment.stretch,
    children: [
      const Text(
        'These rows need verification. Candidate CVEs are previous detections or possible matches. '
        'They do not confirm current KEV exposure or authorise a patch.',
      ),
      _AssessmentStatus(review: review, current: _managed.current),
      const SizedBox(height: 12),
      Align(
        alignment: Alignment.centerLeft,
        child: SegmentedButton<bool>(
          direction: narrow ? Axis.vertical : Axis.horizontal,
          showSelectedIcon: false,
          segments: [
            ButtonSegment(value: false, label: Text(_managed.label('Managed devices'))),
            ButtonSegment(value: true, label: Text(_register.label('Register only'))),
          ],
          selected: {_registerOnly},
          onSelectionChanged: (selection) => setState(() {
            _registerOnly = selection.single;
            _clear();
          }),
        ),
      ),
      const SizedBox(height: 8),
      HintText(
        _registerOnly
            ? 'Register-only entries are outside the managed fleet. Verify serial numbers and agent enrolment.'
            : 'Only devices with gaps appear here. One device can have several gaps.',
      ),
      const SizedBox(height: 12),
      if (_scope.rows.isNotEmpty) ...[_filters(narrow), const SizedBox(height: 12)],
      if (page.isNotEmpty)
        _GapTable(rows: page, narrow: narrow, query: _search.trim().toLowerCase())
      else
        Semantics(liveRegion: true, child: Text(_empty())),
    ],
  );

  Widget _filters(bool narrow) {
    final gap = Semantics(
      label: 'Filter by coverage gap',
      child: KintsugiDropdown<String>(
        value: _reason,
        items: ['', ..._scope.reasons],
        labelOf: (code) => code.isEmpty ? 'All gaps' : _label(code),
        onChanged: (value) => setState(() {
          _reason = value;
          _page = 0;
        }),
      ),
    );
    final search = Row(
      children: [
        Expanded(
          child: Semantics(
            label: 'Search coverage gaps',
            child: SearchField(
              value: _search,
              hintText: 'Host, serial, product or CVE',
              onChanged: (value) => setState(() {
                _search = value;
                _page = 0;
              }),
            ),
          ),
        ),
        IconButton(
          tooltip: 'Clear filters',
          onPressed: _search.isEmpty && _reason.isEmpty ? null : () => setState(_clear),
          icon: const Icon(Icons.filter_alt_off_outlined),
        ),
      ],
    );

    return narrow
        ? Column(children: [gap, const SizedBox(height: 8), search])
        : Row(
            children: [
              Expanded(flex: 2, child: gap),
              const SizedBox(width: 12),
              Expanded(flex: 3, child: search),
            ],
          );
  }

  Widget _pager(int first, int end, int count) => Column(
    mainAxisSize: MainAxisSize.min,
    children: [
      const Divider(),
      Padding(
        padding: const EdgeInsets.symmetric(horizontal: 18, vertical: 6),
        child: Row(
          children: [
            Expanded(
              child: Semantics(
                liveRegion: true,
                child: HintText(count == 1 ? '1 matching row' : 'Showing ${first + 1}–$end of $count'),
              ),
            ),
            if (count > _pageSize) ...[
              IconButton(
                tooltip: 'Previous page',
                onPressed: first == 0 ? null : () => _turnPage(_page - 1),
                icon: const Icon(Icons.chevron_left),
              ),
              IconButton(
                tooltip: 'Next page',
                onPressed: end >= count ? null : () => _turnPage(_page + 1),
                icon: const Icon(Icons.chevron_right),
              ),
            ],
          ],
        ),
      ),
    ],
  );

  String _empty() {
    if (_scope.rows.isNotEmpty) return 'No rows match these filters.';
    if (_registerOnly) {
      return _register.current ? 'No register-only entries to review.' : 'Register enrolment has not been assessed.';
    }
    return _managed.current ? 'No managed device gaps were reported.' : 'Waiting for a current KEV assessment.';
  }
}

/// Scope and gap choices stay fixed during a local search. Never let an expired
/// managed assessment or an unassessed register look like a verified zero.
class _GapList {
  _GapList(KevCoverageGaps review, {required bool registerOnly, required this.current})
    : rows = current ? review.items.where((item) => item.registerOnly == registerOnly).toList() : const [];

  final bool current;
  final List<KevCoverageGap> rows;
  late final List<String> reasons = rows.expand((item) => item.reasons).toSet().toList()
    ..sort((a, b) => _label(a).compareTo(_label(b)));

  String label(String name) => current ? '$name (${rows.length})' : name;

  List<KevCoverageGap> matching(String reason, String search) {
    final query = search.trim().toLowerCase();
    if (reason.isEmpty && query.isEmpty) return rows;
    return rows
        .where((item) => (reason.isEmpty || item.reasons.contains(reason)) && (query.isEmpty || _matches(item, query)))
        .toList();
  }
}

final _date = DateFormat('yyyy-MM-dd HH:mm');

class _AssessmentStatus extends StatelessWidget {
  const _AssessmentStatus({required this.review, required this.current});

  final KevCoverageGaps review;
  final bool current;

  @override
  Widget build(BuildContext context) {
    final dates = [
      if (review.syncedAtUtc case final synced?) 'Last assessment ${_date.format(synced.toLocal())}',
      if (review.validUntilUtc case final expiry? when current) 'Valid until ${_date.format(expiry.toLocal())}',
    ];
    final warnings = [
      if (!current) 'KEV assessment unavailable or expired. Refresh after the next assessment.',
      if (!review.registerCurrent) 'Enrolment has not been assessed. Check the asset register sync.',
    ];
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        if (dates.isNotEmpty) HintText('${dates.join(' · ')} (local time)'),
        if (warnings.isNotEmpty)
          Semantics(
            liveRegion: true,
            child: Text(
              warnings.join(' '),
              style: TextStyle(color: context.palette.amber, fontWeight: FontWeight.w600),
            ),
          ),
      ],
    );
  }
}

class _GapTable extends StatelessWidget {
  const _GapTable({required this.rows, required this.narrow, required this.query});

  final List<KevCoverageGap> rows;
  final bool narrow;
  final String query;

  @override
  Widget build(BuildContext context) => KintsugiTable(
    gutter: 12,
    columns: narrow
        ? const [TableColumnSpec(label: 'Device and checks')]
        : const [TableColumnSpec(label: 'Device'), TableColumnSpec(label: 'What to verify', width: FlexColumnWidth(2))],
    rows: [
      for (final row in rows)
        KintsugiTableRow(
          cells: narrow
              ? [
                  Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [_device(context, row), const SizedBox(height: 6), _checks(context, row)],
                  ),
                ]
              : [_device(context, row), _checks(context, row)],
        ),
    ],
  );

  Widget _device(BuildContext context, KevCoverageGap row) {
    final identity = row.hostname ?? (row.serial.isEmpty ? 'Unknown device' : row.serial);
    final details = [
      if (row.hostname != null && row.serial.isNotEmpty) row.serial,
      if (row.serial.isEmpty) 'Serial unavailable',
      ?row.platform,
      if (row.agentVersion case final version?) 'Agent $version',
    ];
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Text(identity, style: Theme.of(context).textTheme.titleSmall),
        if (details.isNotEmpty) HintText(details.join(' · ')),
        if (row.lastSeenUtc case final seen?) HintText('Last seen ${_date.format(seen.toLocal())}'),
        if (row.hostId case final id?)
          Tooltip(
            message: 'Open the device report for $identity in a new tab',
            child: TextButton(
              onPressed: () => locator<PageNavigator>().openAppRouteInNewTab(Routes.deviceReport(id)),
              child: const Text('Device report'),
            ),
          )
        else if (row.serial.isNotEmpty)
          Tooltip(
            message: 'Search Hosts for ${row.serial} in a new tab',
            child: TextButton(
              onPressed: () => locator<PageNavigator>().openAppRouteInNewTab(Routes.hostsSearch(row.serial)),
              child: const Text('Search Hosts'),
            ),
          ),
      ],
    );
  }

  Widget _checks(BuildContext context, KevCoverageGap row) {
    final steps = {for (final code in row.reasons) _guidance[code]?.$2 ?? 'Review the latest assessment evidence.'};
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Text(
          row.reasons.isEmpty ? 'Verification needed' : row.reasons.map(_label).join(' · '),
          style: Theme.of(context).textTheme.titleSmall,
        ),
        if (steps.isNotEmpty) HintText(steps.join(' ')),
        if (row.storedChecks case final stored?)
          Text(
            stored.applications + stored.operatingSystems + stored.packages == 0
                ? 'Earlier inventory · Partial checks only · ${stored.candidateCves.join(', ')}'
                : 'Earlier inventory · Apps ${stored.applications} · Operating systems ${stored.operatingSystems} · '
                      'Packages ${stored.packages} · ${stored.candidateCves.length} possible KEVs to recheck',
          ),
        if (row.heldFindings > 0)
          Text(
            '${row.heldFindings} previous ${row.heldFindings == 1 ? 'detection' : 'detections'} held for verification',
          ),
        if (row.candidateCves.isNotEmpty) _candidates(context, row),
        if (row.examples.isNotEmpty) Text('Product examples · ${row.examples.join(', ')}'),
        if (!row.registerOnly && row.reasons.contains('unmapped'))
          Tooltip(
            message: 'Open CVE Mapping in a new tab',
            child: TextButton(
              onPressed: () => locator<PageNavigator>().openAppRouteInNewTab(Routes.vulnerabilitiesMapping),
              child: const Text('CVE Mapping'),
            ),
          ),
      ],
    );
  }

  // One version can have many candidates. Show the searched CVE up front so
  // the reason a device matched is visible even before the list is expanded.
  Widget _candidates(BuildContext context, KevCoverageGap row) {
    final cves = row.candidateCves;
    if (cves.length <= 4) return Text('Candidate CVEs · ${cves.join(', ')}');
    final preview = cves.firstWhere((id) => id.toLowerCase().contains(query), orElse: () => cves.first);
    return Material(
      type: MaterialType.transparency,
      child: ExpansionTile(
        key: ValueKey(row.hostId ?? row.serial),
        tilePadding: EdgeInsets.zero,
        expandedAlignment: Alignment.centerLeft,
        title: Text(
          'Candidate CVEs · $preview and ${cves.length - 1} more',
          style: Theme.of(context).textTheme.bodyMedium,
        ),
        children: [Text(cves.where((id) => id != preview).join(', '))],
      ),
    );
  }
}

bool _matches(KevCoverageGap item, String query) {
  bool contains(String? value) => value?.toLowerCase().contains(query) ?? false;
  return contains(item.hostname) ||
      contains(item.serial) ||
      contains(item.platform) ||
      contains(item.agentVersion) ||
      item.candidateCves.any(contains) ||
      item.examples.any(contains) ||
      item.reasons.any((code) => contains(code) || contains(_label(code)));
}

String _label(String code) => _guidance[code]?.$1 ?? code.replaceAll('_', ' ');

const _guidance = <String, (String, String)>{
  'no_assessment': ('No current assessment', 'Check the latest inventory and assessment status.'),
  'last_known': ('Earlier inventory checked', 'New inventory is checked automatically when the device reports.'),
  'windows_history': (
    'Windows build corroborated',
    'Update history matches the build. Refresh the direct OS inventory.',
  ),
  'observed_packages': ('Individual package checks', 'Collect a complete package inventory to verify removals.'),
  'missing_os': ('Missing OS inventory', 'Verify the operating system and build.'),
  'missing_apps': ('Missing app inventory', 'Check the application inventory report.'),
  'missing_packages': ('Missing package inventory', 'Check the system package inventory report.'),
  'missing_store': ('Incomplete Store scan', 'The Windows agent retries the scan automatically.'),
  'package_rule': ('Package identified', 'Kintsugi checks the package again as new product and version rules arrive.'),
  'missing_profiles': ('Incomplete profile scan', 'Verify inventory for all user profiles.'),
  'recent_profiles': ('Earlier profile data', 'Check current installations in each user profile.'),
  'stale_inventory': (
    'Stale inventory',
    'Check the last successful inventory report. A check-in alone is insufficient.',
  ),
  'failed_inventory': ('Failed inventory', 'Check agent logs for collection errors.'),
  'unmapped': ('Unmapped products', 'Kintsugi retries product matching as inventory and advisory evidence change.'),
  'pending_advisories': ('Pending advisories', 'Check the advisory source and refresh status.'),
  'windows_release': ('Release evidence missing', 'Check the Windows release against the Microsoft advisory.'),
  'windows_component': ('Optional component', 'Verify whether the affected Windows feature is installed.'),
  'running_browser': (
    'Running browser unread',
    'The agent could not read which browser version is running. The earlier finding stays open until it can.',
  ),
  'component_absent': (
    'Build vulnerable, component absent',
    'The Windows build is below the fix, but the device reports the affected feature (IIS) is not installed.',
  ),
  'servicing_channel': ('Update channel unclear', 'Check the Windows architecture and servicing channel.'),
  'framework_evidence': ('Framework status unknown', 'Check the .NET Framework security KB in Windows Update.'),
  'unsupported': ('Unsupported platform', 'Verify coverage using the platform vendor’s advisories.'),
  'pending_packages': ('Pending packages', 'Check the package assessment queue.'),
  'held': ('Held findings', 'Recheck earlier detections against current inventory.'),
  'unverified_version': ('Unverified version', 'Compare the installed version with the vendor advisory.'),
  'missing_agent': ('Missing agent', 'Check the serial against enrolled hosts.'),
  'missing_serial': ('Missing serial', 'Check the hardware serial reported by the agent.'),
};
