import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/printer.dart';
import '../../domain/usecases/printer_usecases.dart';
import 'printers_screen.dart' show printerStateChip;

/// The host page's Printers panel: each printer this PC gets, why, whether it is the one made each
/// person's default at sign-in, and what the PC last said. Where "Joe can't print" starts.
///
/// Loads itself, so the host page needs no state for it. It shows only when [GetHostPrinters] is
/// registered, the way the shell's What's new popup needs `GetWhatsNew`: a test that pumps the host
/// page alone gets no panel rather than a locator error.
class HostPrintersPanel extends StatefulWidget {
  const HostPrintersPanel({super.key, required this.hostId});

  final String hostId;

  static bool get available => locator.isRegistered<GetHostPrinters>();

  @override
  State<HostPrintersPanel> createState() => _HostPrintersPanelState();
}

class _HostPrintersPanelState extends State<HostPrintersPanel> {
  List<HostPrinter>? _printers;
  String? _error;

  @override
  void initState() {
    super.initState();
    _load();
  }

  @override
  void didUpdateWidget(HostPrintersPanel oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.hostId != widget.hostId) {
      _printers = null;
      _error = null;
      _load();
    }
  }

  Future<void> _load() async {
    final hostId = widget.hostId;
    bool current() => mounted && hostId == widget.hostId;
    try {
      final printers = await locator<GetHostPrinters>()(hostId);
      if (current()) setState(() => _printers = printers);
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
              Text('PRINTERS', style: Theme.of(context).textTheme.titleMedium),
              const SizedBox(height: 8),
              if (_error case final error?)
                AlertBox.error(error)
              else if (_printers == null)
                const HintText('Loading...')
              else if (_printers!.isEmpty)
                const HintText('No Kintsugi printer applies to this PC.')
              else
                _table(context, _printers!),
            ],
          ),
        ),
      );

  Widget _table(BuildContext context, List<HostPrinter> printers) {
    final chipWidth = [
      for (final s in PrinterInstallState.values) StatusChip.widthFor(context, s.label),
      StatusChip.widthFor(context, 'Pending'),
    ].reduce((a, b) => a > b ? a : b);

    return KintsugiTable(
      minWidth: 860,
      columns: [
        const TableColumnSpec(label: 'Printer', width: FlexColumnWidth(1.3)),
        const TableColumnSpec(label: 'Office', width: FlexColumnWidth(1)),
        const TableColumnSpec(label: 'Match', width: FixedColumnWidth(110)),
        const TableColumnSpec(label: 'Default', width: FixedColumnWidth(80)),
        TableColumnSpec(label: 'State', width: TableColumnSpec.forContent(chipWidth)),
        const TableColumnSpec(label: 'Detail', width: FlexColumnWidth(2.2)),
        const TableColumnSpec(label: 'Reported', width: FixedColumnWidth(140)),
      ],
      rows: [
        for (final printer in printers)
          KintsugiTableRow(
            key: ValueKey('host-printer-${printer.printerId}'),
            cells: [
              Text(printer.name),
              printer.office == null ? const NoValue() : Text(printer.office!),
              Text(printer.match?.label ?? 'Unknown'),
              printer.isDefault ? const Text('Default') : const NoValue(),
              printerStateChip(printer.state),
              printer.detail == null ? const NoValue() : Text(printer.detail!),
              printer.reportedUtc == null ? const NoValue() : LocalTimestamp(printer.reportedUtc),
            ],
          ),
      ],
    );
  }
}
