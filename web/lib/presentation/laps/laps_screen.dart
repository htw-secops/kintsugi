import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:go_router/go_router.dart';

import '../../core/di/locator.dart';
import '../../core/router/app_router.dart';
import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/laps.dart';
import '../../domain/usecases/laps_usecases.dart';
import 'laps_cubits.dart';

/// The fleet's local administrators (IP-1272): one row per host that has reported, with its state, when it was last
/// rotated and when it next will be, how the new password was proved, and any other local administrators found. Reveal and
/// Rotate now are on the host's page, not here: a list of passwords-to-reveal is not a list.
class LapsScreen extends StatelessWidget {
  const LapsScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => LocalAdminFleetCubit(locator<GetLocalAdminFleet>())..load(),
        child: const _LapsView(),
      );
}

class _LapsView extends StatelessWidget {
  const _LapsView();

  @override
  Widget build(BuildContext context) => BlocBuilder<LocalAdminFleetCubit, LocalAdminFleetState>(
        builder: (context, state) {
          final palette = context.palette;
          final overdue = state.rows.where((r) => r.overdue).length;
          return PageScaffold(
            title: 'Local admin',
            subtitle: 'The managed local administrator on each PC: a random password, kept encrypted on the server, rotated '
                'every few weeks and after anyone reveals it. Switch it on in Settings > Local admin.',
            children: [
              if (state.error != null) AlertBox.error(state.error!),
              if (overdue > 0)
                AlertBox.info('$overdue ${overdue == 1 ? 'PC is' : 'PCs are'} overdue: not rotated for the interval plus 3 days, or silent for 7 days.'),
              Row(children: [
                SecondaryButton(key: const Key('laps-refresh'), label: 'Refresh', onPressed: () => context.read<LocalAdminFleetCubit>().load()),
              ]),
              const SizedBox(height: 12),
              if (state.loading && state.rows.isEmpty)
                const HintText('Loading…')
              else if (state.rows.isEmpty)
                const HintText('No PC has reported a local administrator yet.')
              else
                KintsugiTable(
                  minWidth: 1180,
                  columns: const [
                    TableColumnSpec(label: 'Host', width: FlexColumnWidth(1.4)),
                    TableColumnSpec(label: 'State', width: FlexColumnWidth(1.3)),
                    TableColumnSpec(label: 'Account', width: FlexColumnWidth(1)),
                    TableColumnSpec(label: 'Last rotated', width: FixedColumnWidth(140)),
                    TableColumnSpec(label: 'Next rotation', width: FixedColumnWidth(140)),
                    TableColumnSpec(label: 'Proof', width: FixedColumnWidth(80)),
                    TableColumnSpec(label: 'Console path', width: FlexColumnWidth(1)),
                    TableColumnSpec(label: 'Local admins', width: FlexColumnWidth(1.6)),
                    TableColumnSpec(label: 'Legacy', width: FlexColumnWidth(1)),
                  ],
                  rows: [
                    for (final row in state.rows)
                      KintsugiTableRow(
                        key: ValueKey('laps-row-${row.hostId}'),
                        cells: [
                          InkWell(
                            onTap: () => context.go(Routes.hosts),
                            child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
                              Text(row.hostname),
                              HintText(row.serialNumber),
                            ]),
                          ),
                          Wrap(spacing: 6, runSpacing: 4, children: [
                            StatusChip(row.state, statusKey: row.state == 'ok' ? 'up-to-date' : 'update-available'),
                            if (row.overdue) const StatusChip('Overdue', statusKey: 'patch-failed'),
                            if (!row.enabled) const StatusChip('Not enabled', statusKey: 'unknown'),
                          ]),
                          row.account.isEmpty ? const NoValue() : Text(row.account, style: AppTheme.mono(color: palette.text, size: 13)),
                          LocalTimestamp(row.lastRotatedUtc),
                          Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
                            LocalTimestamp(row.nextRotationUtc),
                            if (row.rotatePending) const HintText('asked for'),
                          ]),
                          row.proof.isEmpty ? const NoValue() : Text(row.proof),
                          row.consolePath.isEmpty ? const NoValue() : Text(row.consolePath),
                          _admins(context, row),
                          row.legacyPresent.isEmpty ? const NoValue() : Text(row.legacyPresent.join(', ')),
                        ],
                      ),
                  ],
                ),
              if (state.rows.isNotEmpty) ...[
                const SizedBox(height: 8),
                const HintText('Other local administrators than the managed account are highlighted. Open a PC from Hosts to reveal or rotate its password.'),
              ],
            ],
          );
        },
      );

  Widget _admins(BuildContext context, HostLocalAdmin row) {
    if (row.localAdmins.isEmpty) return const NoValue();
    final palette = context.palette;
    return Wrap(spacing: 6, runSpacing: 2, children: [
      for (final name in row.localAdmins)
        Text(
          name,
          style: name.toLowerCase() == row.account.toLowerCase()
              ? Theme.of(context).textTheme.bodySmall
              : Theme.of(context).textTheme.bodySmall?.copyWith(color: palette.amber, fontWeight: FontWeight.w600),
        ),
    ]);
  }
}
