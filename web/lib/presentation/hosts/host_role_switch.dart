import 'package:flutter/material.dart';

import '../../domain/entities/enums.dart';

/// "End-user devices | Servers": the one switch the Hosts, Software and Baselines pages share (IP-1129, IP-1141), so the
/// three read and behave alike. Each side's label carries how many of the page's things are on it: hosts on the Hosts
/// page, rules on the other two. Everything below it works within the side it chooses.
///
/// Every page that has it keeps the side in the address the same way, `?role=servers` for Servers and nothing for
/// End-user devices ([hostRoleFromQuery] in `hosts_filters.dart`), so a link or the browser's Back button lands on the
/// side it left. The keys (`role-switch`, `role-endUserDevice`, `role-server`) are what the tests press.
class HostRoleSwitch extends StatelessWidget {
  const HostRoleSwitch({
    super.key,
    required this.role,
    required this.endUserDeviceCount,
    required this.serverCount,
    required this.onChanged,
  });

  final HostRole role;
  final int endUserDeviceCount;
  final int serverCount;
  final ValueChanged<HostRole> onChanged;

  @override
  Widget build(BuildContext context) => Align(
        alignment: Alignment.centerLeft,
        child: SegmentedButton<HostRole>(
          key: const Key('role-switch'),
          showSelectedIcon: false,
          segments: [
            ButtonSegment(
              value: HostRole.endUserDevice,
              label: Text('End-user devices ($endUserDeviceCount)', key: const Key('role-endUserDevice')),
            ),
            ButtonSegment(
              value: HostRole.server,
              label: Text('Servers ($serverCount)', key: const Key('role-server')),
            ),
          ],
          selected: {role},
          onSelectionChanged: (chosen) => onChanged(chosen.single),
        ),
      );
}
