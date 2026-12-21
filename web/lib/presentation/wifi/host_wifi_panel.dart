import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/wifi_network.dart';
import '../../domain/usecases/wifi_usecases.dart';
import 'wifi_screen.dart' show wifiStateChip;

/// The host page's Wi-Fi panel: each network this device is sent, what it last said, and when it last joined.
/// Shown for every platform. Loads itself, and only when [GetHostWifi] is registered, as the Printers panel does.
class HostWifiPanel extends StatefulWidget {
  const HostWifiPanel({super.key, required this.hostId});

  final String hostId;

  static bool get available => locator.isRegistered<GetHostWifi>();

  @override
  State<HostWifiPanel> createState() => _HostWifiPanelState();
}

class _HostWifiPanelState extends State<HostWifiPanel> {
  List<HostWifi>? _networks;
  String? _error;

  @override
  void initState() {
    super.initState();
    _load();
  }

  @override
  void didUpdateWidget(HostWifiPanel oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.hostId != widget.hostId) {
      _networks = null;
      _error = null;
      _load();
    }
  }

  Future<void> _load() async {
    final hostId = widget.hostId;
    bool current() => mounted && hostId == widget.hostId;
    try {
      final networks = await locator<GetHostWifi>()(hostId);
      if (current()) setState(() => _networks = networks);
    } on ApiException catch (error) {
      if (current()) setState(() => _error = error.message);
    } catch (_) {
      if (current()) setState(() => _error = "The server's answer could not be read.");
    }
  }

  @override
  Widget build(BuildContext context) => KintsugiPanel(
        child: Padding(
          padding: const EdgeInsets.all(16),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              Text('WI-FI', style: Theme.of(context).textTheme.titleMedium),
              const SizedBox(height: 8),
              if (_error case final error?)
                AlertBox.error(error)
              else if (_networks == null)
                const HintText('Loading...')
              else if (_networks!.isEmpty)
                const HintText('No Kintsugi Wi-Fi network is sent to this device.')
              else
                _table(context, _networks!),
            ],
          ),
        ),
      );

  Widget _table(BuildContext context, List<HostWifi> networks) {
    final chipWidth = [for (final s in WifiHostState.values) StatusChip.widthFor(context, s.label)].reduce((a, b) => a > b ? a : b);

    return KintsugiTable(
      minWidth: 820,
      columns: [
        const TableColumnSpec(label: 'Network', width: FlexColumnWidth(1.3)),
        TableColumnSpec(label: 'State', width: TableColumnSpec.forContent(chipWidth)),
        const TableColumnSpec(label: 'Version', width: FixedColumnWidth(110), alignRight: true),
        const TableColumnSpec(label: 'Last joined', width: FixedColumnWidth(170)),
        const TableColumnSpec(label: 'Detail', width: FlexColumnWidth(2)),
      ],
      rows: [
        for (final network in networks)
          KintsugiTableRow(
            key: ValueKey('host-wifi-${network.networkId}'),
            cells: [
              Text(network.ssid),
              wifiStateChip(network.state),
              Text(network.revision == null ? 'of ${network.networkRevision}' : '${network.revision} of ${network.networkRevision}'),
              network.lastJoinedUtc == null ? const NoValue() : LocalTimestamp(network.lastJoinedUtc),
              network.detail == null ? const NoValue() : Text(network.detail!),
            ],
          ),
      ],
    );
  }
}
