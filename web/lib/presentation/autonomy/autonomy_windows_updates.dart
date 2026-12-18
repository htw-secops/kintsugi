import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';

import '../../core/router/app_router.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/autonomy.dart';

/// Percent of [part] in [whole], one decimal, "0%" for an empty whole.
String windowsUpdatePercent(int part, int whole) {
  if (whole == 0) return '0%';
  final value = part * 100 / whole;
  return '${value.toStringAsFixed(value == value.roundToDouble() ? 0 : 1)}%';
}

/// The word and chip colour for a state the server names.
({String label, String statusKey}) windowsUpdateState(String state) =>
    switch (state) {
      'update-failed' => (label: 'Update failed', statusKey: 'patch-failed'),
      'due-soon' => (label: 'Due soon', statusKey: 'update-available'),
      'behind' => (label: 'Behind', statusKey: 'patch-failed'),
      'restart-pending' => (
        label: 'Restart pending',
        statusKey: 'update-available',
      ),
      'old-build' => (label: 'Old Windows build', statusKey: 'patch-failed'),
      _ => (label: 'Cannot tell', statusKey: 'unknown'),
    };

/// The states that need somebody, worst first. Each PC's own line carries the server's advice; this is the summary above.
const _needsDoing = [
  'update-failed',
  'behind',
  'restart-pending',
  'old-build',
  'cannot-tell',
  'due-soon',
];

int _countFor(WindowsUpdateStatus s, String state) => switch (state) {
  'update-failed' => s.updateFailed,
  'behind' => s.behind,
  'restart-pending' => s.restartPending,
  'old-build' => s.oldBuild,
  'cannot-tell' => s.cannotTell,
  'due-soon' => s.dueSoon,
  _ => 0,
};

String _adviceFor(String state) => switch (state) {
  'update-failed' => 'The update failed on these PCs. Open Failed Updates, fix the cause, then Patch now.',
  'behind' => 'Past the grace days with nothing wrong reported. Patch now.',
  'restart-pending' => 'Installed and waiting for a restart. The restart policy forces it, or ask the person to restart.',
  'old-build' =>
    'Windows is out of support. Needs a feature upgrade or a replacement PC.',
  'cannot-tell' =>
    'Kintsugi cannot read the Windows build. Check that the agent reports it.',
  _ => 'Inside the grace days. They install on their own schedule; Patch now to speed it up.',
};

/// Windows updates right now: how many online PCs have the newest update, what is failing, what changed in the last
/// day, and what needs doing for each PC that is not current. A live view; the monthly figures stay in the reports.
class WindowsUpdatesCard extends StatefulWidget {
  const WindowsUpdatesCard({super.key, required this.status});

  final WindowsUpdateStatus status;

  @override
  State<WindowsUpdatesCard> createState() => _WindowsUpdatesCardState();
}

class _WindowsUpdatesCardState extends State<WindowsUpdatesCard> {
  bool _open = false;

  @override
  Widget build(BuildContext context) {
    final s = widget.status;
    final text = Theme.of(context).textTheme;
    final notCurrentOnline = s.onlinePcs - s.current;

    Widget number(String key, String label, int value, {String? hint}) =>
        SizedBox(
          width: 150,
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(
                '$value',
                key: Key('windows-updates-$key'),
                style: text.headlineSmall,
              ),
              Text(label, style: text.labelLarge),
              if (hint != null) HintText(hint),
            ],
          ),
        );

    return KintsugiPanel(
      key: const Key('windows-updates-card'),
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text('WINDOWS UPDATES RIGHT NOW', style: text.titleMedium),
            const SizedBox(height: 4),
            HintText(
              s.latestReleaseUtc == null
                  ? 'No Windows update baseline is set, so no PC can be judged.'
                  : 'Windows PCs that are online now. Servers are left out. The newest update came out ${s.daysSinceRelease} '
                        'day${s.daysSinceRelease == 1 ? '' : 's'} ago.',
            ),
            const SizedBox(height: 12),
            Text(
              '${s.current} of ${s.onlinePcs} online PCs have the newest update (${windowsUpdatePercent(s.current, s.onlinePcs)})',
              key: const Key('windows-updates-headline'),
              style: text.titleLarge,
            ),
            const SizedBox(height: 4),
            HintText(
              s.onlinePcs == 0
                  ? 'No Windows PC is online right now, so there is nothing to count.'
                  : notCurrentOnline == 0
                  ? 'Every online PC has it.'
                  : '$notCurrentOnline online PC${notCurrentOnline == 1 ? '' : 's'} still need${notCurrentOnline == 1 ? 's' : ''} it. '
                        '${s.updatedLast24Hours} installed an update in the last 24 hours.',
            ),
            const SizedBox(height: 12),
            Wrap(
              spacing: 24,
              runSpacing: 12,
              children: [
                number('current', 'Have it', s.current),
                number(
                  'update-failed',
                  'Update failed',
                  s.updateFailed,
                  hint: 'will not fix itself',
                ),
                number(
                  'behind',
                  'Behind',
                  s.behind,
                  hint: 'past the grace days',
                ),
                number('restart-pending', 'Restart pending', s.restartPending),
                number(
                  'due-soon',
                  'Due soon',
                  s.dueSoon,
                  hint: 'inside the grace days',
                ),
                number('old-build', 'Old Windows build', s.oldBuild),
                number('cannot-tell', 'Cannot tell', s.cannotTell),
                number(
                  'updated-24h',
                  'Updated in 24 hours',
                  s.updatedLast24Hours,
                ),
              ],
            ),
            if (_needsDoing.any((k) => _countFor(s, k) > 0) ||
                s.offlineBehind > 0) ...[
              const SizedBox(height: 16),
              Text('WHAT NEEDS DOING', style: text.titleSmall),
              const SizedBox(height: 4),
              for (final k in _needsDoing)
                if (_countFor(s, k) > 0)
                  Padding(
                    padding: const EdgeInsets.symmetric(vertical: 3),
                    child: Row(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        SizedBox(
                          width: 150,
                          child: Align(
                            alignment: Alignment.centerLeft,
                            child: StatusChip(
                              windowsUpdateState(k).label,
                              statusKey: windowsUpdateState(k).statusKey,
                            ),
                          ),
                        ),
                        SizedBox(width: 40, child: Text('${_countFor(s, k)}')),
                        Expanded(child: HintText(_adviceFor(k))),
                      ],
                    ),
                  ),
              if (s.offlineBehind > 0)
                Padding(
                  padding: const EdgeInsets.symmetric(vertical: 3),
                  child: Row(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      const SizedBox(
                        width: 150,
                        child: Align(
                          alignment: Alignment.centerLeft,
                          child: StatusChip('Offline', statusKey: 'unknown'),
                        ),
                      ),
                      SizedBox(width: 40, child: Text('${s.offlineBehind}')),
                      const Expanded(
                        child: HintText(
                          'Behind and not online, so not counted above. They cannot update until they connect. '
                          'If one stays away, contact the person or replace it.',
                        ),
                      ),
                    ],
                  ),
                ),
            ],
            if (s.devicesTotal > 0) ...[
              const SizedBox(height: 10),
              LinkText(
                key: const Key('windows-updates-toggle'),
                label: _open
                    ? 'Hide the PCs'
                    : 'Show the ${s.devicesTotal} PCs that are not current',
                onTap: () => setState(() => _open = !_open),
              ),
            ],
            if (_open) ...[
              const SizedBox(height: 8),
              for (final d in s.devices)
                Padding(
                  padding: const EdgeInsets.symmetric(vertical: 3),
                  child: Row(
                    children: [
                      Expanded(flex: 3, child: Text(d.hostname)),
                      SizedBox(
                        width: 150,
                        child: Align(
                          alignment: Alignment.centerLeft,
                          child: StatusChip(
                            windowsUpdateState(d.state).label,
                            statusKey: windowsUpdateState(d.state).statusKey,
                          ),
                        ),
                      ),
                      SizedBox(
                        width: 70,
                        child: HintText(d.online ? 'online' : 'offline'),
                      ),
                      Expanded(
                        flex: 7,
                        child: HintText(
                          d.nextStep.isEmpty ? d.reason : d.nextStep,
                        ),
                      ),
                      LinkText(
                        label: 'Open',
                        onTap: () => context.go(Routes.hostActivity(d.hostId)),
                      ),
                    ],
                  ),
                ),
              if (s.devicesTotal > s.devices.length)
                HintText(
                  'Showing ${s.devices.length} of ${s.devicesTotal}. Online PCs come first, the worst first.',
                ),
            ],
          ],
        ),
      ),
    );
  }
}
