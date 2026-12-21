import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:go_router/go_router.dart';

import '../../core/di/locator.dart';
import '../../core/router/app_router.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/wifi_network.dart';
import '../../domain/usecases/wifi_usecases.dart';
import '../printers/printers_screen.dart' show confirmPrinterAction;
import 'wifi_bloc.dart';
import 'wifi_network_dialog.dart';

/// The Wi-Fi screen: the networks Kintsugi keeps on Windows, macOS and Linux devices, who gets each, and how far
/// each has got (IP-1266). The server's half is "Wi-Fi networks" in `src/CLAUDE.md`; each agent's is its `wifi`
/// module. The password is write-only: nothing on this screen can show one.
class WifiScreen extends StatelessWidget {
  const WifiScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => WifiBloc(
          getNetworks: locator<GetWifiNetworks>(),
          saveNetwork: locator<SaveWifiNetwork>(),
          deleteNetwork: locator<DeleteWifiNetwork>(),
          getHosts: locator<GetWifiNetworkHosts>(),
        )..add(const WifiRequested()),
        child: const _WifiView(),
      );
}

class _WifiView extends StatelessWidget {
  const _WifiView();

  @override
  Widget build(BuildContext context) => const BlocBuilder<WifiBloc, WifiState>(builder: _build);

  static Widget _build(BuildContext context, WifiState state) {
    final bloc = context.read<WifiBloc>();
    final networks = state.networks;

    return PageScaffold(
      title: 'Wi-Fi',
      subtitle: 'Wi-Fi networks on Windows, macOS and Linux devices: each device that is sent a network joins it '
          'at its next hourly check-in, and keeps it current.',
      children: [
        if (state.error case final error? when error.isNotEmpty) AlertBox.error(error),
        if (state.notice case final notice? when notice.isNotEmpty) AlertBox.success(notice),
        if (networks == null)
          EmptyPanel(state.loading ? 'Loading networks...' : 'Could not load the networks.')
        else ...[
          SectionHeader(
            title: 'Networks',
            hints: const [
              HintText(
                'A new network goes only to the devices on its pilot list until you choose Every device, so you can '
                'try it on a few first. A device keeps a network until you delete it or take the device off the list.',
              ),
              HintText(
                'Up to date counts devices on the latest saved version. Joined on this version counts devices that '
                'were connected to it at a check-in since the last change.',
              ),
            ],
            actions: [
              SecondaryButton(
                label: 'Reload',
                onPressed: state.busy ? null : () => bloc.add(const WifiRequested(showSpinner: false)),
              ),
              PrimaryButton(
                key: const ValueKey('wifi-add'),
                label: 'Add network',
                busy: state.busy,
                onPressed: () => edit(context, bloc, null),
              ),
            ],
          ),
          if (networks.isEmpty)
            const EmptyPanel('No networks yet. Add one.')
          else
            _NetworksTable(state: state, networks: networks),
        ],
      ],
    );
  }

  /// Opens the add or edit dialog over this screen's bloc.
  static Future<void> edit(BuildContext context, WifiBloc bloc, WifiNetwork? network) async {
    bloc.add(const WifiEditorOpened());
    await showDialog<void>(
      context: context,
      barrierDismissible: false,
      builder: (_) => BlocProvider.value(value: bloc, child: WifiNetworkDialog(network: network)),
    );
  }
}

class _NetworksTable extends StatelessWidget {
  const _NetworksTable({required this.state, required this.networks});

  final WifiState state;
  final List<WifiNetwork> networks;

  @override
  Widget build(BuildContext context) {
    final bloc = context.read<WifiBloc>();

    return KintsugiTable(
      minWidth: 1260,
      columns: const [
        TableColumnSpec(label: 'SSID', width: FlexColumnWidth(1.5)),
        TableColumnSpec(label: 'Security', width: FlexColumnWidth(1.1)),
        TableColumnSpec(label: 'Platforms', width: FlexColumnWidth(1.2)),
        TableColumnSpec(label: 'Sent to', width: FlexColumnWidth(1.2)),
        TableColumnSpec(label: 'Version', width: FixedColumnWidth(80), alignRight: true),
        TableColumnSpec(label: 'Up to date', width: FixedColumnWidth(100), alignRight: true),
        TableColumnSpec(label: 'Joined on this version', width: FixedColumnWidth(150), alignRight: true),
        TableColumnSpec(label: 'Failed', width: FixedColumnWidth(76), alignRight: true),
        TableColumnSpec(label: 'No Wi-Fi', width: FixedColumnWidth(90), alignRight: true),
        TableColumnSpec(label: 'Actions', width: FixedColumnWidth(150)),
      ],
      rows: [
        for (final network in networks)
          KintsugiTableRow(
            key: ValueKey('wifi-${network.id}'),
            cells: [
              // A Wrap, not a Row: the column is narrow and a long SSID plus the tag must flow, not overflow.
              Wrap(
                spacing: 8,
                runSpacing: 4,
                crossAxisAlignment: WrapCrossAlignment.center,
                children: [
                  LinkText(label: network.ssid, onTap: () => bloc.add(WifiRowToggled(network.id))),
                  if (network.hidden) const StatusChip('Hidden', statusKey: 'unknown'),
                ],
              ),
              Text(network.security?.label ?? 'Unknown'),
              Text(network.platforms.join(', ')),
              Text(network.everyone ? 'Every device' : 'Pilot · ${network.pilotHosts.length} devices'),
              _Count(network.revision, plain: true),
              Align(
                alignment: Alignment.centerRight,
                child: Text('${network.current} / ${network.served}', key: ValueKey('current-${network.id}')),
              ),
              _Count(network.joinedCurrent, key: ValueKey('joined-${network.id}')),
              _Count(network.failed, alert: true, key: ValueKey('failed-${network.id}')),
              _Count(network.notApplicable, key: ValueKey('na-${network.id}')),
              Row(
                mainAxisSize: MainAxisSize.min,
                children: [
                  IconActionButton(
                    icon: state.expandedId == network.id ? Icons.expand_less : Icons.expand_more,
                    tooltip: 'Show the devices ${network.ssid} is sent to',
                    onPressed: () => bloc.add(WifiRowToggled(network.id)),
                  ),
                  IconActionButton(
                    key: ValueKey('edit-${network.id}'),
                    icon: Icons.edit_outlined,
                    tooltip: 'Edit ${network.ssid}',
                    onPressed: state.busy ? null : () => _WifiView.edit(context, bloc, network),
                  ),
                  IconActionButton(
                    key: ValueKey('delete-${network.id}'),
                    icon: Icons.delete_outline,
                    danger: true,
                    tooltip: 'Delete ${network.ssid}',
                    onPressed: state.busy ? null : () => _confirmDelete(context, network),
                  ),
                ],
              ),
            ],
            expanded: state.expandedId == network.id ? _NetworkHosts(state: state) : null,
          ),
      ],
    );
  }

  static Future<void> _confirmDelete(BuildContext context, WifiNetwork network) async {
    final bloc = context.read<WifiBloc>();
    final confirmed = await confirmPrinterAction(
      context,
      title: 'Delete ${network.ssid}?',
      message: "Remove '${network.ssid}' from ${network.installedAnyRevision} devices? Each one forgets this network "
          'at its next check-in, within an hour.',
      action: 'Delete',
    );
    if (confirmed) bloc.add(WifiDeleted(network.id));
  }
}

class _Count extends StatelessWidget {
  const _Count(this.count, {super.key, this.alert = false, this.plain = false});

  final int count;
  final bool alert;

  /// A plain number, not a badge: the version is not a tally.
  final bool plain;

  @override
  Widget build(BuildContext context) => Align(
        alignment: Alignment.centerRight,
        child: plain ? Text('$count') : CountBadge(count, alert: alert && count > 0),
      );
}

/// A network's row opened: the devices it is sent to and what each last said.
class _NetworkHosts extends StatelessWidget {
  const _NetworkHosts({required this.state});

  final WifiState state;

  @override
  Widget build(BuildContext context) {
    if (state.hostsError case final error?) return AlertBox.error(error);
    final hosts = state.hosts;
    if (hosts == null) return const HintText('Loading the devices...');
    if (hosts.isEmpty) {
      return const HintText('No device gets this network yet. Add devices to its pilot list, or choose Every device.');
    }

    final chipWidth = [for (final s in WifiHostState.values) StatusChip.widthFor(context, s.label)].reduce((a, b) => a > b ? a : b);

    return KintsugiTable(
      minWidth: 980,
      columns: [
        const TableColumnSpec(label: 'Device', width: FlexColumnWidth(1.2)),
        const TableColumnSpec(label: 'Platform', width: FixedColumnWidth(100)),
        TableColumnSpec(label: 'State', width: TableColumnSpec.forContent(chipWidth)),
        const TableColumnSpec(label: 'Version', width: FixedColumnWidth(80), alignRight: true),
        const TableColumnSpec(label: 'Last joined', width: FixedColumnWidth(190)),
        const TableColumnSpec(label: 'Detail', width: FlexColumnWidth(2.2)),
      ],
      rows: [
        for (final host in hosts)
          KintsugiTableRow(
            key: ValueKey('wifi-host-${host.hostId}'),
            cells: [
              LinkText(label: host.hostname, onTap: () => context.go(Routes.hostActivity(host.hostId))),
              Text(host.platform),
              wifiStateChip(host.state),
              host.revision == null ? const NoValue() : Text('${host.revision}'),
              host.lastJoinedUtc == null
                  ? const NoValue()
                  : Column(crossAxisAlignment: CrossAxisAlignment.start, mainAxisSize: MainAxisSize.min, children: [
                      LocalTimestamp(host.lastJoinedUtc),
                      if (host.lastJoinedRevision != null) HintText('on version ${host.lastJoinedRevision}'),
                    ]),
              host.detail == null ? const NoValue() : Text(host.detail!),
            ],
          ),
      ],
    );
  }
}

/// A device's state for one network.
StatusChip wifiStateChip(WifiHostState state) => StatusChip(state.label, statusKey: state.statusKey);
