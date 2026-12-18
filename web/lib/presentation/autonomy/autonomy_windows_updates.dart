import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';
import 'package:intl/intl.dart';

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
({String label, String statusKey}) windowsUpdateState(String state) => switch (state) {
      'due-soon' => (label: 'Due soon', statusKey: 'update-available'),
      'behind' => (label: 'Behind', statusKey: 'patch-failed'),
      'restart-pending' => (label: 'Restart pending', statusKey: 'update-available'),
      'old-build' => (label: 'Old Windows build', statusKey: 'patch-failed'),
      _ => (label: 'Cannot tell', statusKey: 'unknown'),
    };

/// "Who has this month's Windows update": the online Windows PCs by state, how many are away and behind, and the PCs that
/// are not current. It is the answer to "why is not everyone patched", with the names behind each number.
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
    final released = s.latestReleaseUtc;
    final notCurrent = s.devices;

    Widget number(String key, String label, int value, {String? hint}) => SizedBox(
          width: 150,
          child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
            Text('$value', key: Key('windows-updates-$key'), style: Theme.of(context).textTheme.headlineSmall),
            Text(label, style: Theme.of(context).textTheme.labelLarge),
            if (hint != null) HintText(hint),
          ]),
        );

    return KintsugiPanel(
      key: const Key('windows-updates-card'),
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
          Text('WINDOWS UPDATES: WHO HAS THE NEWEST ONE', style: Theme.of(context).textTheme.titleMedium),
          const SizedBox(height: 4),
          HintText(
            released == null
                ? 'No Windows update baseline is set, so no PC can be judged.'
                : 'The newest update came out ${DateFormat('d MMM y').format(released.toLocal())}, ${s.daysSinceRelease} '
                    'day${s.daysSinceRelease == 1 ? '' : 's'} ago. The numbers are the Windows PCs that are online now. '
                    'Servers are left out. "Behind" starts ${s.graceDays} days after the release.',
          ),
          const SizedBox(height: 12),
          Wrap(spacing: 24, runSpacing: 12, children: [
            number('current', 'Have it', s.current, hint: '${windowsUpdatePercent(s.current, s.onlinePcs)} of ${s.onlinePcs} online'),
            number('due-soon', 'Due soon', s.dueSoon, hint: 'inside the grace days'),
            number('behind', 'Behind', s.behind, hint: 'past the grace days'),
            number('restart-pending', 'Restart pending', s.restartPending, hint: 'installed or waiting'),
            number('old-build', 'Old Windows build', s.oldBuild, hint: 'no longer serviced'),
            number('cannot-tell', 'Cannot tell', s.cannotTell, hint: 'no build or baseline'),
          ]),
          if (s.offlineBehind > 0) ...[
            const SizedBox(height: 10),
            HintText(
              '${s.offlineBehind} more PC${s.offlineBehind == 1 ? ' is' : 's are'} behind too, but offline now, '
              'so they are not in the numbers above.',
            ),
          ],
          if (s.devicesTotal > 0) ...[
            const SizedBox(height: 10),
            LinkText(
              key: const Key('windows-updates-toggle'),
              label: _open ? 'Hide the PCs' : 'Show the ${s.devicesTotal} PCs that are not current',
              onTap: () => setState(() => _open = !_open),
            ),
          ],
          if (_open) ...[
            const SizedBox(height: 8),
            for (final d in notCurrent)
              Padding(
                padding: const EdgeInsets.symmetric(vertical: 3),
                child: Row(children: [
                  Expanded(flex: 3, child: Text(d.hostname)),
                  SizedBox(
                    width: 150,
                    child: Align(
                      alignment: Alignment.centerLeft,
                      child: StatusChip(windowsUpdateState(d.state).label, statusKey: windowsUpdateState(d.state).statusKey),
                    ),
                  ),
                  SizedBox(width: 90, child: HintText(d.online ? 'online' : 'offline')),
                  Expanded(flex: 6, child: HintText(d.daysBehind == null ? d.reason : '${d.reason} · ${d.daysBehind} days')),
                  LinkText(label: 'Open', onTap: () => context.go(Routes.hostActivity(d.hostId))),
                ]),
              ),
            if (s.devicesTotal > notCurrent.length)
              HintText('Showing ${notCurrent.length} of ${s.devicesTotal}. Online PCs come first, the ones that are behind first.'),
          ],
        ]),
      ),
    );
  }
}
