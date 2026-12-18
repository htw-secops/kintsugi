import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';

import '../../core/router/app_router.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/autonomy.dart';
import 'autonomy_windows_updates.dart';

/// The states that need somebody, worst first. Each device's own line carries the server's advice; this is the summary above.
const _needsDoing = ['update-failed', 'behind', 'restart-pending', 'cannot-tell', 'due-soon'];

int _countFor(SystemUpdateStatus s, String state) => switch (state) {
  'update-failed' => s.updateFailed,
  'behind' => s.behind,
  'restart-pending' => s.restartPending,
  'cannot-tell' => s.cannotTell,
  'due-soon' => s.dueSoon,
  _ => 0,
};

String _adviceFor(String state, int graceHours) => switch (state) {
  'update-failed' => 'The update failed on these devices. Open Failed Updates, fix the cause, then Patch now.',
  'behind' => 'An update has waited $graceHours hours or more with nothing wrong reported. Patch now.',
  'restart-pending' => 'Installed and waiting for a restart. The restart policy forces it, or ask the person to restart.',
  'cannot-tell' => 'The agent has not reported an update check yet. Check that it is running.',
  _ => 'An update arrived in the last $graceHours hours. It installs on its own schedule; Patch now to speed it up.',
};

/// Mac or Linux updates right now, the Windows card's counterpart: how many online devices have no update waiting, what is
/// failing, what changed in the last day, and what needs doing for each device that is not current. There is no table of
/// newest updates for these systems, so "behind" means an update the agent found has been waiting for the grace hours.
class SystemUpdatesCard extends StatefulWidget {
  const SystemUpdatesCard({super.key, required this.status});

  final SystemUpdateStatus status;

  @override
  State<SystemUpdatesCard> createState() => _SystemUpdatesCardState();
}

class _SystemUpdatesCardState extends State<SystemUpdatesCard> {
  bool _open = false;

  @override
  Widget build(BuildContext context) {
    final s = widget.status;
    final text = Theme.of(context).textTheme;
    final id = s.system.toLowerCase();
    final notCurrentOnline = s.onlineDevices - s.current;

    Widget number(String key, String label, int value, {String? hint}) => SizedBox(
          width: 150,
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text('$value', key: Key('system-updates-$id-$key'), style: text.headlineSmall),
              Text(label, style: text.labelLarge),
              if (hint != null) HintText(hint),
            ],
          ),
        );

    return KintsugiPanel(
      key: Key('system-updates-card-$id'),
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text('${s.system.toUpperCase()} UPDATES RIGHT NOW', style: text.titleMedium),
            const SizedBox(height: 4),
            HintText(
              '${s.system} devices that are online now. Servers are left out. An update that has waited ${s.graceHours} hours '
              'or more counts as behind.',
            ),
            const SizedBox(height: 12),
            Text(
              '${s.current} of ${s.onlineDevices} online devices have no update waiting '
              '(${windowsUpdatePercent(s.current, s.onlineDevices)})',
              key: Key('system-updates-$id-headline'),
              style: text.titleLarge,
            ),
            const SizedBox(height: 4),
            HintText(
              s.onlineDevices == 0
                  ? 'No ${s.system} device is online right now, so there is nothing to count.'
                  : notCurrentOnline == 0
                  ? 'Every online device is current.'
                  : '$notCurrentOnline online device${notCurrentOnline == 1 ? '' : 's'} still need${notCurrentOnline == 1 ? 's' : ''} an update. '
                        '${s.updatedLast24Hours} installed an update in the last 24 hours.',
            ),
            const SizedBox(height: 12),
            Wrap(
              spacing: 24,
              runSpacing: 12,
              children: [
                number('current', 'Current', s.current),
                number('update-failed', 'Update failed', s.updateFailed, hint: 'will not fix itself'),
                number('behind', 'Behind', s.behind, hint: 'past ${s.graceHours} hours'),
                number('restart-pending', 'Restart pending', s.restartPending),
                number('due-soon', 'Due soon', s.dueSoon, hint: 'inside ${s.graceHours} hours'),
                number('cannot-tell', 'Cannot tell', s.cannotTell),
                number('updated-24h', 'Updated in 24 hours', s.updatedLast24Hours),
              ],
            ),
            if (_needsDoing.any((k) => _countFor(s, k) > 0) || s.offlineBehind > 0) ...[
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
                            child: StatusChip(windowsUpdateState(k).label, statusKey: windowsUpdateState(k).statusKey),
                          ),
                        ),
                        SizedBox(width: 40, child: Text('${_countFor(s, k)}')),
                        Expanded(child: HintText(_adviceFor(k, s.graceHours))),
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
                        child: Align(alignment: Alignment.centerLeft, child: StatusChip('Offline', statusKey: 'unknown')),
                      ),
                      SizedBox(width: 40, child: Text('${s.offlineBehind}')),
                      const Expanded(
                        child: HintText(
                          'Waiting on an update and not online, so not counted above. They cannot update until they connect. '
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
                key: Key('system-updates-$id-toggle'),
                label: _open ? 'Hide the devices' : 'Show the ${s.devicesTotal} devices that are not current',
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
                          child: StatusChip(windowsUpdateState(d.state).label, statusKey: windowsUpdateState(d.state).statusKey),
                        ),
                      ),
                      SizedBox(width: 70, child: HintText(d.online ? 'online' : 'offline')),
                      Expanded(flex: 7, child: HintText(d.nextStep.isEmpty ? d.reason : d.nextStep)),
                      LinkText(label: 'Open', onTap: () => context.go(Routes.hostActivity(d.hostId))),
                    ],
                  ),
                ),
              if (s.devicesTotal > s.devices.length)
                HintText('Showing ${s.devices.length} of ${s.devicesTotal}. Online devices come first, the worst first.'),
            ],
          ],
        ),
      ),
    );
  }
}
