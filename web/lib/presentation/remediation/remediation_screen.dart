import 'dart:async';

import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/platform/page_navigator.dart';
import '../../core/router/app_router.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/remediation.dart';
import '../../domain/entities/enums.dart';
import '../../domain/usecases/remediation_usecases.dart';

/// Which screen a task's fix is on. A task names the fix, not the address, so the server does not know the routes.
String remediationFixRoute(String fixKind, {String? target}) => switch (fixKind) {
      'sign' => Routes.upgradeScripts,
      'mapping' => Routes.vulnerabilitiesMappingFor(status: CpeMappingStatus.suggested.name),
      'owner' => Routes.applicationsManaged,
      'repair' => Routes.applicationsFailed,
      'patch' || 'research' => target == null ? Routes.applications : Routes.applicationsNamed(target),
      'vendor' => Routes.vulnerabilitiesAffected('applications'),
      'devices' => Routes.vulnerabilitiesAffected('devices'),
      'queue' || 'autonomy' => Routes.autonomy,
      _ => Routes.vulnerabilities,
    };

enum _View { all, person, automatic, kev, cve, patching, blocked, done }

const _groups = ['now', 'next', 'later', 'blocked', 'done'];

String _groupLabel(String group) => switch (group) {
      'now' => 'Now',
      'next' => 'Next',
      'later' => 'Later',
      'blocked' => 'Blocked',
      _ => 'Done today',
    };

String _kindLabel(String kind) => switch (kind) {
      'kev' => 'KEV',
      'cve' => 'CVE',
      'patching' => 'Patching',
      'script' => 'Script',
      _ => 'Mapping',
    };

String _kindKey(String kind) => switch (kind) {
      'kev' => 'cve-critical',
      'cve' => 'cve-medium',
      'patching' => 'update-available',
      _ => 'cve-unscored',
    };

/// What to fix first, as a table an administrator can work down: exploited CVEs, then how bad, each row naming its fix
/// and keeping who started it. The rows are worked out from the other screens' data every time; only Start and Done
/// are remembered, so a problem that goes away leaves the list on its own.
class RemediationScreen extends StatefulWidget {
  const RemediationScreen({super.key});

  @override
  State<RemediationScreen> createState() => _RemediationScreenState();
}

class _RemediationScreenState extends State<RemediationScreen> {
  List<RemediationTask>? _tasks;
  Timer? _devicesExpiry;
  bool _devicesUnavailable = false;
  String? _error;
  DateTime? _lastCheckedUtc;
  DateTime? _nextCheckUtc;
  _View _view = _View.all;
  bool _busy = false;

  @override
  void initState() {
    super.initState();
    _load();
  }

  @override
  void dispose() {
    _devicesExpiry?.cancel();
    super.dispose();
  }

  Future<void> _load() async {
    setState(() {
      _busy = true;
      _error = null;
    });
    try {
      _adopt(await locator<GetRemediation>()());
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  void _adopt(RemediationBoard board) {
    if (!mounted) return;
    _devicesExpiry?.cancel();
    final remaining = board.devicesValidUntilUtc?.difference(DateTime.now().toUtc());
    setState(() {
      _tasks = board.tasks;
      _lastCheckedUtc = board.lastCheckedUtc;
      _nextCheckUtc = board.nextCheckUtc;
      _devicesUnavailable = remaining == null || remaining <= Duration.zero;
    });
    if (remaining != null && remaining > Duration.zero) {
      _devicesExpiry = Timer(remaining, () => setState(() => _devicesUnavailable = true));
    }
  }

  /// The server's own 3-hour check, now: it reads the approval repository and closes what is no longer a problem.
  Future<void> _check() async {
    setState(() {
      _busy = true;
      _error = null;
    });
    try {
      _adopt(await locator<RunRemediationCheck>()());
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  Future<void> _set(RemediationTask task, String action, {bool openFix = false}) async {
    try {
      await locator<SetRemediationStatus>()(task, action);
      // The fix opens in a new tab, so this list stays where the administrator was working.
      if (openFix) locator<PageNavigator>().openAppRouteInNewTab(remediationFixRoute(task.fixKind, target: task.target));
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    }
    await _load();
  }

  bool _shown(RemediationTask t) => switch (_view) {
        _View.all => !t.isDone,
        _View.person => t.needs == 'person' && !t.isDone,
        _View.automatic => t.needs == 'automatic' && !t.isDone,
        _View.kev => t.kind == 'kev' && !t.isDone,
        _View.cve => t.kind == 'cve' && !t.isDone,
        _View.patching => t.kind == 'patching' && !t.isDone,
        _View.blocked => t.group == 'blocked' && !t.isDone,
        _View.done => t.isDone,
      };

  @override
  Widget build(BuildContext context) {
    final tasks = _tasks;
    final shown = tasks?.where((t) => _shown(t) && (!_devicesUnavailable || t.key != 'devices:kev' || t.isDone)).toList()
        ?? const <RemediationTask>[];
    return PageScaffold(
      title: 'Remediation',
      subtitle: 'What to fix first, worst first: exploited CVEs, then how bad, then how many devices. Press Start to '
          'take a task and open where it is fixed. It leaves this list when the problem is gone.',
      children: [
        if (_error != null) ...[AlertBox.error(_error!), const SizedBox(height: 12)],
        if (_devicesUnavailable) ...[
          const HintText('KEV device count unavailable. Reload after the next Kintsugi assessment.'),
          const SizedBox(height: 12),
        ],
        Wrap(
          spacing: 12,
          runSpacing: 8,
          crossAxisAlignment: WrapCrossAlignment.center,
          children: [
            SegmentedButton<_View>(
              segments: [
                for (final (view, label) in [
                  (_View.all, 'All'),
                  (_View.person, 'Needs a person'),
                  (_View.automatic, 'Automatic'),
                  (_View.kev, 'Exploited (KEV)'),
                  (_View.cve, 'CVEs'),
                  (_View.patching, 'Patching'),
                  (_View.blocked, 'Blocked'),
                  (_View.done, 'Done today'),
                ])
                  ButtonSegment(value: view, label: Text(label)),
              ],
              selected: {_view},
              showSelectedIcon: false,
              onSelectionChanged: (s) => setState(() => _view = s.first),
            ),
            SecondaryButton(label: 'Reload', onPressed: _busy ? null : _load),
            SecondaryButton(key: const Key('check-now'), label: 'Check now', onPressed: _busy ? null : _check),
            if (tasks != null) HintText('${shown.length} ${shown.length == 1 ? 'task' : 'tasks'} in this view'),
          ],
        ),
        const SizedBox(height: 8),
        if (tasks != null) _Summary(tasks: tasks, lastCheckedUtc: _lastCheckedUtc, nextCheckUtc: _nextCheckUtc),
        const SizedBox(height: 12),
        if (tasks == null)
          EmptyPanel(_error == null ? 'Loading…' : 'Could not load the tasks.')
        else if (shown.isEmpty)
          EmptyPanel(_view == _View.done ? 'Nothing has been finished today.' :
              _devicesUnavailable && (_view == _View.all || _view == _View.kev)
                  ? 'Waiting for a current KEV assessment.' : 'Nothing to fix in this view.')
        else
          for (final group in _groups)
            if (shown.any((t) => (t.isDone ? 'done' : t.group) == group)) ...[
              _GroupHeader(group: group, count: shown.where((t) => (t.isDone ? 'done' : t.group) == group).length),
              KintsugiTable(
                minWidth: 1100,
                columns: [
                  const TableColumnSpec(label: 'Done', width: FixedColumnWidth(60)),
                  const TableColumnSpec(label: 'Task', width: FlexColumnWidth(3)),
                  // Sized to the widest chip, so "PATCHING" does not break mid-word.
                  TableColumnSpec(label: 'Type', width: TableColumnSpec.forContent(StatusChip.widthFor(context, 'Patching'))),
                  const TableColumnSpec(label: 'Why', width: FlexColumnWidth(2.4)),
                  const TableColumnSpec(label: 'Affects', width: FlexColumnWidth(1.2)),
                  const TableColumnSpec(label: 'Fix', width: FlexColumnWidth(1.6)),
                  // Sized to the longest badge, as Type is.
                  TableColumnSpec(label: 'Status', width: TableColumnSpec.forContent(StatusChip.widthFor(context, 'Done automatically'))),
                  const TableColumnSpec(label: '', width: FixedColumnWidth(160)),
                ],
                rows: [
                  for (final t in shown.where((t) => (t.isDone ? 'done' : t.group) == group))
                    KintsugiTableRow(
                      key: ValueKey('task-${t.key}'),
                      cells: [
                        Checkbox(
                          key: Key('done-${t.key}'),
                          value: t.isDone,
                          onChanged: (_) => _set(t, t.isDone ? 'reopen' : 'done'),
                        ),
                        // The title goes where Start goes, without recording anything: look first, then start.
                        InkWell(
                          key: Key('open-${t.key}'),
                          onTap: t.isDone
                              ? null
                              : () => locator<PageNavigator>().openAppRouteInNewTab(remediationFixRoute(t.fixKind, target: t.target)),
                          child: Text(t.title, style: const TextStyle(fontWeight: FontWeight.w600, decoration: TextDecoration.underline)),
                        ),
                        StatusChip(_kindLabel(t.kind), statusKey: _kindKey(t.kind)),
                        Text(t.why),
                        Text(t.affects),
                        Text(t.fix),
                        _StatusCell(task: t),
                        t.isDone
                            ? const SizedBox()
                            : PrimaryButton(
                                key: Key('start-${t.key}'),
                                label: t.isStarted ? 'Open' : 'Start',
                                onPressed: () => _set(t, 'start', openFix: true),
                              ),
                      ],
                    ),
                ],
              ),
              const SizedBox(height: 12),
            ],
      ],
    );
  }
}

class _GroupHeader extends StatelessWidget {
  const _GroupHeader({required this.group, required this.count});

  final String group;
  final int count;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.only(top: 8, bottom: 6),
        child: Row(
          children: [
            Text(_groupLabel(group), style: Theme.of(context).textTheme.titleMedium?.copyWith(color: context.palette.text)),
            const SizedBox(width: 8),
            Text('$count'),
          ],
        ),
      );
}

/// The badge says who has to act; the line under it says where the task is.
class _StatusCell extends StatelessWidget {
  const _StatusCell({required this.task});

  final RemediationTask task;

  static (String, String) _badge(RemediationTask t) => switch (t.needs) {
        'done' => (t.closedByCheck ? 'Done automatically' : 'Done', 'up-to-date'),
        'automatic' => ('Automatic', 'managed-elsewhere'),
        _ => ('Needs a person', 'review-sign'),
      };

  static String detail(RemediationTask t) {
    if (t.isDone) return t.closedByCheck ? 'The check found the problem gone' : 'Done${t.owner == null ? '' : ' by ${t.owner}'}';
    if (t.isStarted) return 'In progress${t.owner == null ? '' : ' · ${t.owner}'}';
    if (t.reopened) return 'Open again: still not fixed';
    return switch (t.status) {
      'waiting' => 'Fix approved, waiting for devices',
      'blocked' => 'Waiting',
      _ => t.needs == 'automatic' ? 'Waiting on devices' : 'Open',
    };
  }

  @override
  Widget build(BuildContext context) {
    final (label, key) = _badge(task);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      mainAxisSize: MainAxisSize.min,
      children: [StatusChip(label, statusKey: key), const SizedBox(height: 4), Text(detail(task))],
    );
  }
}

/// One line that answers "what do I have to do?": how many tasks need a person, how many clear themselves, and when
/// the server last checked and will check next.
class _Summary extends StatelessWidget {
  const _Summary({required this.tasks, required this.lastCheckedUtc, required this.nextCheckUtc});

  final List<RemediationTask> tasks;
  final DateTime? lastCheckedUtc;
  final DateTime? nextCheckUtc;

  static String _clock(DateTime utc) {
    final t = utc.toLocal();
    return '${t.hour.toString().padLeft(2, '0')}:${t.minute.toString().padLeft(2, '0')}';
  }

  @override
  Widget build(BuildContext context) {
    final open = tasks.where((t) => !t.isDone);
    final person = open.where((t) => t.needs == 'person').length;
    final automatic = open.where((t) => t.needs == 'automatic').length;
    final closed = tasks.where((t) => t.closedByCheck).length;
    final checked = lastCheckedUtc == null
        ? 'Not checked yet. The first check runs a few minutes after the server starts.'
        : 'Last checked ${_clock(lastCheckedUtc!)}${nextCheckUtc == null ? '' : ' · next check about ${_clock(nextCheckUtc!)}'}';
    return HintText(
      '$person need a person · $automatic clear by themselves · $closed closed automatically today · $checked. '
      'Kintsugi checks every 3 hours; Check now runs it straight away.',
    );
  }
}
