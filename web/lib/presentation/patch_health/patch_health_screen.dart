import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/router/app_router.dart';
import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/usecases/host_usecases.dart';
import '../../domain/usecases/patch_failure_usecases.dart';
import 'patch_health_model.dart';
import 'patch_now_dialog.dart';

/// Which hosts are failing to patch, why, and what to do about it — on one screen, so nobody has to
/// open Failed Updates, then Hosts, then the host itself to piece the answer together.
///
/// Read-only: it explains and links, and acts on nothing. Patching a host from here is a separate
/// piece of work because it changes managed machines, which needs its own confirmation and its own
/// warning to the person at the keyboard.
class PatchHealthScreen extends StatefulWidget {
  const PatchHealthScreen({super.key});

  @override
  State<PatchHealthScreen> createState() => _PatchHealthScreenState();
}

class _PatchHealthScreenState extends State<PatchHealthScreen> {
  List<HealthItem>? _items;

  /// Failures the server closed today as false positives — an information tile, not a filter.
  int _autoResolved = 0;
  String? _error;
  bool _loading = false;
  HealthKind? _kind;
  String _search = '';
  String? _expandedKey;

  /// Whether the "By problem" tab is showing: failing hosts grouped by what is wrong, biggest first.
  bool _byProblem = false;
  String? _expandedGroup;

  /// Every host Kintsugi knows, which is what a problem's share of the fleet is measured against.
  int _fleetSize = 0;

  /// Hosts ticked for "Patch selected", by host id: a host failing twice is one machine, and patching
  /// it twice would be nonsense.
  final Set<String> _selected = {};

  /// What the last "Patch now" said happened, shown above the table until the next one.
  String? _notice;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load() async {
    setState(() {
      _loading = true;
      _error = null;
    });
    try {
      final failuresFuture = locator<GetPatchFailures>()();
      final hostsFuture = locator<GetHosts>()();
      final failures = await failuresFuture;
      final hosts = await hostsFuture;
      if (!mounted) return;
      setState(() {
        _items = buildHealthItems(failures: failures, hosts: hosts);
        // End-user devices only, as the rows are (IP-1129).
        _fleetSize = endUserDevices(hosts).length;
        _autoResolved = autoResolvedToday(failures, DateTime.now());
      });
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    } finally {
      if (mounted) setState(() => _loading = false);
    }
  }

  /// Every row the button can act on, one per host.
  List<HealthItem> get _patchable {
    final seen = <String>{};
    return [
      for (final item in _items ?? const <HealthItem>[])
        if (item.canPatchNow && seen.add(item.hostId)) item,
    ];
  }

  Future<void> _patch(List<HealthItem> targets) async {
    if (targets.isEmpty) return;
    final result = await showPatchNowDialog(context, targets);
    if (result == null || !mounted) return;

    setState(() {
      _selected.clear();
      final skipped = result.notRequested;
      _notice = 'Patch now sent to ${result.requested} host${result.requested == 1 ? '' : 's'}. '
          'Each picks it up within a minute, whether or not anybody is signed in to it, '
          'and follows the rule in the dialog.'
          '${skipped.isEmpty ? '' : ' Not sent to ${skipped.join(', ')}: not registered, or in maintenance mode.'}';
    });
  }

  _Tabs _tabs(List<HealthItem> items) => _Tabs(
        items: items,
        kind: _kind,
        byProblem: _byProblem,
        problemCount: buildProblemGroups(items, fleetSize: _fleetSize, now: DateTime.now()).length,
        onKind: (kind) => setState(() {
          _kind = kind;
          _byProblem = false;
          _expandedKey = null;
        }),
        onByProblem: () => setState(() => _byProblem = true),
      );

  List<HealthItem> get _visible {
    final needle = _search.trim().toLowerCase();
    return [
      for (final item in _items ?? const <HealthItem>[])
        if ((_kind == null || item.kind == _kind) &&
            (needle.isEmpty ||
                item.hostname.toLowerCase().contains(needle) ||
                item.subject.toLowerCase().contains(needle) ||
                item.cause.toLowerCase().contains(needle) ||
                (item.details?.toLowerCase().contains(needle) ?? false)))
          item,
    ];
  }

  @override
  Widget build(BuildContext context) {
    final items = _items;

    return PageScaffold(
      title: 'Patch Health',
      children: [
        SectionHeader(
          title: 'Hosts That Are Failing To Patch',
          hints: const [
            HintText(
              'Every host with an update that failed or cannot be tried, with the reason in plain '
              'words and what to do about it. Click a row for the error and the details.',
            ),
            HintText(
              'It is built from the Failed Updates queue and the host list, so a row clears itself '
              'when that host next reports the update as installed. A host that is offline with '
              'updates waiting is listed too, since it is not failing, only unreachable.',
            ),
          ],
          actions: [SecondaryButton(label: 'Reload', onPressed: _loading ? null : _load)],
        ),
        if (_error != null) ...[AlertBox.error(_error!), const SizedBox(height: 12)],
        if (_notice != null) ...[AlertBox.success(_notice!), const SizedBox(height: 12)],
        if (items == null)
          EmptyPanel(_loading ? 'Loading…' : 'Could not load Patch Health.')
        else ...[
          _Tiles(items: items, autoResolved: _autoResolved, selected: _byProblem ? null : _kind, onSelect: (kind) => setState(() {
                _kind = kind;
                _byProblem = false;
                _expandedKey = null;
              })),
          const SizedBox(height: 16),
          if (items.isEmpty)
            const EmptyPanel('No host is failing to patch, and none is offline with updates waiting.')
          else if (_byProblem)
            _ProblemView(
              tabs: _tabs(items),
              groups: buildProblemGroups(items, fleetSize: _fleetSize, now: DateTime.now()),
              fleetSize: _fleetSize,
              expandedKey: _expandedGroup,
              onToggle: (key) => setState(() => _expandedGroup = _expandedGroup == key ? null : key),
              onPatch: _patch,
            )
          else
            _Table(
              tabs: _tabs(items),
              items: _visible,
              search: _search,
              expandedKey: _expandedKey,
              patchable: _patchable,
              selected: _selected,
              onSelect: (hostId, on) => setState(() => on ? _selected.add(hostId) : _selected.remove(hostId)),
              onSelectAll: (on) => setState(() {
                _selected.clear();
                if (on) _selected.addAll(_patchable.map((i) => i.hostId));
              }),
              onPatch: _patch,
              onSearch: (value) => setState(() => _search = value),
              onToggle: (key) => setState(() => _expandedKey = _expandedKey == key ? null : key),
            ),
        ],
      ],
    );
  }
}

String _kindLabel(HealthKind? kind) => switch (kind) {
      null => 'All',
      HealthKind.osUpdate => 'Operating system',
      HealthKind.application => 'Applications',
      HealthKind.offline => 'Offline',
    };

class _Tiles extends StatelessWidget {
  const _Tiles({
    required this.items,
    required this.autoResolved,
    required this.selected,
    required this.onSelect,
  });

  final List<HealthItem> items;
  final int autoResolved;
  final HealthKind? selected;
  final void Function(HealthKind? kind) onSelect;

  int _count(HealthKind kind) => items.where((i) => i.kind == kind).length;

  @override
  Widget build(BuildContext context) {
    final tiles = <(String, int, HealthKind?)>[
      ('Hosts needing attention', hostsNeedingAttention(items), null),
      ('Operating system failures', _count(HealthKind.osUpdate), HealthKind.osUpdate),
      ('Application failures', _count(HealthKind.application), HealthKind.application),
      ('Offline with updates waiting', _count(HealthKind.offline), HealthKind.offline),
      ('Auto-resolved today (false positive)', autoResolved, null),
    ];

    return Wrap(
      spacing: 12,
      runSpacing: 12,
      children: [
        for (final (label, count, kind) in tiles)
          SizedBox(
            width: 250,
            child: InkWell(
              // The auto-resolved tile only informs: those rows are already off the queue.
              onTap: label.startsWith('Auto-resolved') ? null : () => onSelect(kind),
              child: KintsugiPanel(
                child: Container(
                  padding: const EdgeInsets.all(14),
                  decoration: selected == kind && !label.startsWith('Auto-resolved')
                      ? BoxDecoration(border: Border.all(color: context.palette.action))
                      : null,
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        '$count',
                        style: AppTheme.label(
                          color: label.startsWith('Auto-resolved')
                              ? context.palette.green
                              : count > 0 && kind != HealthKind.offline
                                  ? context.palette.red
                                  : context.palette.action,
                          size: 28,
                        ),
                      ),
                      const SizedBox(height: 4),
                      Text(
                        label.toUpperCase(),
                        style: AppTheme.label(color: context.palette.muted, size: 9.9,),
                      ),
                    ],
                  ),
                ),
              ),
            ),
          ),
      ],
    );
  }
}

class _Table extends StatelessWidget {
  const _Table({
    required this.tabs,
    required this.items,
    required this.search,
    required this.expandedKey,
    required this.patchable,
    required this.selected,
    required this.onSelect,
    required this.onSelectAll,
    required this.onPatch,
    required this.onSearch,
    required this.onToggle,
  });

  final Widget tabs;
  final List<HealthItem> items;
  final String search;
  final String? expandedKey;
  final List<HealthItem> patchable;
  final Set<String> selected;
  final void Function(String hostId, bool on) onSelect;
  final void Function(bool on) onSelectAll;
  final void Function(List<HealthItem> targets) onPatch;
  final void Function(String value) onSearch;
  final void Function(String key) onToggle;

  @override
  Widget build(BuildContext context) => Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          tabs,
          const SizedBox(height: 12),
          // Choosing which hosts to patch, rather than a single "patch everything" button: the person
          // pressing it decides, and a host that is failing for a reason a restart will not fix can
          // be left out.
          Row(
            children: [
              Checkbox(
                tristate: true,
                value: selected.isEmpty ? false : (selected.length == patchable.length ? true : null),
                onChanged: patchable.isEmpty ? null : (value) => onSelectAll(value ?? false),
              ),
              // The label is part of the control: tapping the words ticks the box, as it would in any
              // form.
              InkWell(
                onTap: patchable.isEmpty ? null : () => onSelectAll(selected.length != patchable.length),
                child: const Text('Select all'),
              ),
              const SizedBox(width: 16),
              PrimaryButton(
                label: 'Patch selected (${selected.length})',
                onPressed: selected.isEmpty
                    ? null
                    : () => onPatch([for (final item in patchable) if (selected.contains(item.hostId)) item]),
              ),
              const SizedBox(width: 12),
              const Expanded(
                child: HintText(
                  'Windows and Linux hosts with an operating system update waiting. Each host decides for itself '
                  'whether anybody is at it.',
                ),
              ),
            ],
          ),
          const SizedBox(height: 12),
          KintsugiTable(
            minWidth: 1000,
            columns: [
              const TableColumnSpec(label: '', width: FixedColumnWidth(48)),
              TableColumnSpec(
                label: 'Host',
                width: const FlexColumnWidth(1.3),
                filter: SearchField(value: search, hintText: 'Search host, cause or output…', onChanged: onSearch),
              ),
              const TableColumnSpec(label: 'Why it is failing', width: FlexColumnWidth(2)),
              const TableColumnSpec(label: 'Tries', width: FixedColumnWidth(70)),
              const TableColumnSpec(label: 'Since', width: FlexColumnWidth(1)),
              const TableColumnSpec(label: 'What to do', width: FlexColumnWidth(2)),
              const TableColumnSpec(label: 'Actions', width: FixedColumnWidth(120)),
            ],
            rows: [
              for (final item in items)
                KintsugiTableRow(
                  cells: [
                    Tooltip(
                      message: item.canPatchNow
                          ? 'Select to patch'
                          : 'Patch now is for Windows and Linux hosts with an operating system update waiting',
                      child: Checkbox(
                        value: selected.contains(item.hostId),
                        onChanged: item.canPatchNow ? (value) => onSelect(item.hostId, value ?? false) : null,
                      ),
                    ),
                    Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        LinkText(label: item.hostname, onTap: () => context.go(Routes.hostActivity(item.hostId))),
                        if (item.operatingSystem case final os?) HintText(os),
                      ],
                    ),
                    // Stacked rather than side by side: the cause is a chip as wide as its sentence,
                    // and beside the name it squeezed "macOS update" into four lines.
                    Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        Text(item.subject),
                        const SizedBox(height: 4),
                        StatusChip(
                          item.cause,
                          statusKey: item.kind == HealthKind.offline ? 'update-available' : 'patch-failed',
                        ),
                      ],
                    ),
                    item.tries == 0 ? const NoValue() : Text('${item.tries}'),
                    LocalTimestamp(item.since),
                    HintText(item.suggestedFix),
                    Row(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        if (item.canPatchNow)
                          IconActionButton(
                            icon: Icons.system_update_alt,
                            tooltip: 'Patch now',
                            onPressed: () => onPatch([item]),
                          ),
                        IconActionButton(
                          icon: expandedKey == item.key ? Icons.expand_less : Icons.expand_more,
                          tooltip: 'Show the details',
                          onPressed: () => onToggle(item.key),
                        ),
                      ],
                    ),
                  ],
                  expanded: expandedKey == item.key ? _Details(item: item) : null,
                ),
            ],
          ),
          if (items.isEmpty)
            const Padding(
              padding: EdgeInsets.only(top: 16),
              child: EmptyPanel('Nothing matches.'),
            ),
        ],
      );
}

class _Tabs extends StatelessWidget {
  const _Tabs({
    required this.items,
    required this.kind,
    required this.byProblem,
    required this.problemCount,
    required this.onKind,
    required this.onByProblem,
  });

  final List<HealthItem> items;
  final HealthKind? kind;
  final bool byProblem;
  final int problemCount;
  final void Function(HealthKind? kind) onKind;
  final VoidCallback onByProblem;

  int _count(HealthKind? k) => k == null ? items.length : items.where((i) => i.kind == k).length;

  @override
  Widget build(BuildContext context) => Wrap(
        spacing: 8,
        runSpacing: 8,
        children: [
          for (final k in <HealthKind?>[null, ...HealthKind.values])
            _TabButton(
              label: '${_kindLabel(k)} (${_count(k)})',
              selected: !byProblem && kind == k,
              onTap: () => onKind(k),
            ),
          _TabButton(label: 'By problem ($problemCount)', selected: byProblem, onTap: onByProblem),
        ],
      );
}

class _ProblemView extends StatelessWidget {
  const _ProblemView({
    required this.tabs,
    required this.groups,
    required this.fleetSize,
    required this.expandedKey,
    required this.onToggle,
    required this.onPatch,
  });

  final Widget tabs;
  final List<ProblemGroup> groups;
  final int fleetSize;
  final String? expandedKey;
  final void Function(String key) onToggle;
  final void Function(List<HealthItem> targets) onPatch;

  static String _priorityLabel(ProblemPriority p) => switch (p) {
        ProblemPriority.critical => 'Critical',
        ProblemPriority.high => 'High',
        ProblemPriority.medium => 'Medium',
      };

  static String _age(DateTime? since) {
    if (since == null) return '';
    final days = DateTime.now().difference(since).inDays;
    return days < 1 ? 'Today' : '$days day${days == 1 ? '' : 's'}';
  }

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final fixNow = groups.where((g) => g.priority != ProblemPriority.medium).length;
    final biggest = groups.isEmpty ? 0 : groups.map((g) => g.hostCount).reduce((a, b) => a > b ? a : b);
    final newToday = groups.fold<int>(0, (sum, g) => sum + g.newIn24Hours);
    final stats = <(String, int, bool)>[
      ('Problems to fix now', fixNow, fixNow > 0),
      ('Problems in all', groups.length, false),
      ('Hosts in the biggest group', biggest, false),
      ('New in 24 hours', newToday, newToday > 0),
    ];

    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        tabs,
        const SizedBox(height: 12),
        const HintText(
          'Failing hosts grouped by what is wrong, biggest first. Critical is a tenth of the fleet or '
          'more, or $criticalNewIn24Hours or more newly failing in a day; High is 3% of the fleet or more. '
          'Offline hosts are not listed: they are not failing.',
        ),
        const SizedBox(height: 12),
        Wrap(
          spacing: 12,
          runSpacing: 12,
          children: [
            for (final (label, count, hot) in stats)
              SizedBox(
                width: 250,
                child: KintsugiPanel(
                  child: Padding(
                    padding: const EdgeInsets.all(14),
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text('$count', style: AppTheme.label(color: hot ? palette.red : palette.action, size: 28)),
                        const SizedBox(height: 4),
                        Text(label.toUpperCase(), style: AppTheme.label(color: palette.muted, size: 9.9)),
                      ],
                    ),
                  ),
                ),
              ),
          ],
        ),
        const SizedBox(height: 16),
        KintsugiTable(
          minWidth: 900,
          columns: const [
            TableColumnSpec(label: 'Priority', width: FixedColumnWidth(110)),
            TableColumnSpec(label: 'Problem', width: FlexColumnWidth(2.5)),
            TableColumnSpec(label: 'Hosts affected', width: FlexColumnWidth(1.2)),
            TableColumnSpec(label: 'Oldest', width: FixedColumnWidth(110)),
            TableColumnSpec(label: 'New in 24 hours', width: FixedColumnWidth(120)),
            TableColumnSpec(label: 'Actions', width: FixedColumnWidth(120)),
          ],
          rows: [
            for (final group in groups)
              KintsugiTableRow(
                key: ValueKey(group.key),
                cells: [
                  StatusChip(
                    _priorityLabel(group.priority),
                    statusKey: group.priority == ProblemPriority.medium ? 'update-available' : 'patch-failed',
                  ),
                  Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      Text(group.cause),
                      HintText('${group.subject} · ${group.suggestedFix}'),
                    ],
                  ),
                  Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      Text('${group.hostCount}${fleetSize == 0 ? '' : ' of $fleetSize'}'),
                      const SizedBox(height: 4),
                      LinearProgressIndicator(
                        value: fleetSize == 0 ? 0 : (group.hostCount / fleetSize).clamp(0.0, 1.0),
                        minHeight: 6,
                      ),
                    ],
                  ),
                  Text(_age(group.oldestSince)),
                  Text(group.newIn24Hours == 0 ? '0' : '+${group.newIn24Hours}'),
                  Row(
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      IconActionButton(
                        icon: expandedKey == group.key ? Icons.expand_less : Icons.expand_more,
                        tooltip: 'Show the hosts',
                        onPressed: () => onToggle(group.key),
                      ),
                    ],
                  ),
                ],
                expanded: expandedKey == group.key ? _GroupHosts(group: group, onPatch: onPatch) : null,
              ),
          ],
        ),
      ],
    );
  }
}

class _GroupHosts extends StatelessWidget {
  const _GroupHosts({required this.group, required this.onPatch});

  final ProblemGroup group;
  final void Function(List<HealthItem> targets) onPatch;

  @override
  Widget build(BuildContext context) {
    // One row per host, as the Patch now dialog expects.
    final seen = <String>{};
    final patchable = [for (final i in group.items) if (i.canPatchNow && seen.add(i.hostId)) i];

    return Padding(
      padding: const EdgeInsets.symmetric(vertical: 8),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          const SubHeadingTight('Hosts in this group, most tries first'),
          const SizedBox(height: 6),
          Wrap(
            spacing: 16,
            runSpacing: 4,
            children: [
              for (final item in group.items)
                LinkText(
                  label: item.tries == 0 ? item.hostname : '${item.hostname} · ${item.tries} tries',
                  onTap: () => context.go(Routes.hostActivity(item.hostId)),
                ),
            ],
          ),
          if (patchable.isNotEmpty) ...[
            const SizedBox(height: 12),
            PrimaryButton(label: 'Patch ${patchable.length} now', onPressed: () => onPatch(patchable)),
          ],
        ],
      ),
    );
  }
}

class _TabButton extends StatelessWidget {
  const _TabButton({required this.label, required this.selected, required this.onTap});

  final String label;
  final bool selected;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;

    return InkWell(
      onTap: onTap,
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
        decoration: BoxDecoration(
          border: Border.all(color: selected ? palette.action : Colors.transparent),
          borderRadius: BorderRadius.circular(4),
        ),
        child: Text(
          label.toUpperCase(),
          style: AppTheme.label(color: selected ? palette.action : palette.muted, size: 10.5,),
        ),
      ),
    );
  }
}

class _Details extends StatelessWidget {
  const _Details({required this.item});

  final HealthItem item;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final style = Theme.of(context).textTheme.bodyMedium;

    return Padding(
      padding: const EdgeInsets.symmetric(vertical: 8),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Text(item.cause, style: style?.copyWith(fontWeight: FontWeight.w700, color: palette.action)),
          const SizedBox(height: 4),
          Text(item.explanation, style: style),
          const SizedBox(height: 10),
          const SubHeadingTight('What to do'),
          const SizedBox(height: 4),
          Text(item.suggestedFix, style: style),
          if (item.details case final details?) ...[
            const SizedBox(height: 12),
            const SubHeadingTight('What the run reported'),
            const SizedBox(height: 6),
            Container(
              width: double.infinity,
              constraints: const BoxConstraints(maxHeight: 220),
              padding: const EdgeInsets.all(14),
              decoration: BoxDecoration(
                color: palette.accentWash(0.04),
                border: Border.all(color: palette.border),
                borderRadius: BorderRadius.circular(4),
              ),
              child: SingleChildScrollView(
                child: Text(details, style: AppTheme.mono(color: palette.text, size: 12.5)),
              ),
            ),
          ],
          const SizedBox(height: 12),
          if (item.kind != HealthKind.offline)
            SecondaryButton(
              label: 'Open in Failed Updates',
              onPressed: () => context.go(Routes.applicationsFailed),
            ),
        ],
      ),
    );
  }
}
