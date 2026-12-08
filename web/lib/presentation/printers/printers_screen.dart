import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:go_router/go_router.dart';

import '../../core/di/locator.dart';
import '../../core/platform/file_picker.dart';
import '../../core/router/app_router.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/printer.dart';
import '../../domain/usecases/printer_usecases.dart';
import 'printer_dialog.dart';
import 'printer_import_dialog.dart';
import 'printers_bloc.dart';

/// The Printers screen: the office printers Kintsugi puts on Windows PCs, who gets each, how far each
/// has got, the driver library, and the one-off import of the NinjaOne printer script's file (IP-1089).
///
/// The server's half is "Printers" in `src/CLAUDE.md`; the Windows agent's is `printers.rs`. The
/// screen's own decisions are under "Printers" in `web/CLAUDE.md`.
class PrintersScreen extends StatelessWidget {
  const PrintersScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => PrintersBloc(
          getPrinters: locator<GetPrinters>(),
          savePrinter: locator<SavePrinter>(),
          deletePrinter: locator<DeletePrinter>(),
          getPrinterHosts: locator<GetPrinterHosts>(),
          uploadDriverPackage: locator<UploadPrinterDriverPackage>(),
          deleteDriverPackage: locator<DeletePrinterDriverPackage>(),
          saveOfficeAddresses: locator<SaveOfficeAddresses>(),
        )..add(const PrintersRequested()),
        child: const _PrintersView(),
      );
}

/// What every page that adds printers has to say: a network starts switched off.
const printerNetworksOffNote = 'A printer\'s networks start switched off. Until you switch them on it '
    'reaches only the PCs on its list, so you can try it on one PC before the whole office gets it.';

class _PrintersView extends StatelessWidget {
  const _PrintersView();

  @override
  Widget build(BuildContext context) => const BlocBuilder<PrintersBloc, PrintersState>(builder: _build);

  static Widget _build(BuildContext context, PrintersState state) {
    final bloc = context.read<PrintersBloc>();
    final noPackages = state.driverPackages.isEmpty;

    return PageScaffold(
      title: 'Printers',
      subtitle: 'Office printers on Windows PCs: each PC in a printer\'s office network, or on its list, '
          'gets the queue at its next hourly check-in.',
      children: [
        if (state.error case final error? when error.isNotEmpty) AlertBox.error(error),
        if (state.notice case final notice? when notice.isNotEmpty) AlertBox.success(notice),
        if (state.overview == null)
          EmptyPanel(state.loading ? 'Loading printers...' : 'Could not load the printers.')
        else ...[
          SectionHeader(
            title: 'Printers',
            hints: const [
              HintText(printerNetworksOffNote),
              HintText(
                'A PC keeps a printer it has had, as a laptop keeps the printer of an office it visited, '
                'until you delete the printer or take the PC off its list. Pending is a PC the printer '
                'applies to that has not reported it yet.',
              ),
            ],
            actions: [
              SecondaryButton(
                label: 'Reload',
                onPressed: state.busy ? null : () => bloc.add(const PrintersRequested(showSpinner: false)),
              ),
              SecondaryButton(
                label: 'Import from NinjaOne',
                tooltip: 'Bring in the NinjaOne printer script\'s printer-config.json, with a dry run first.',
                onPressed: state.busy ? null : () => _import(context, bloc),
              ),
              PrimaryButton(
                label: 'Add Printer',
                busy: state.busy,
                onPressed: noPackages ? null : () => _edit(context, bloc, null),
              ),
            ],
          ),
          if (noPackages)
            const Padding(
              padding: EdgeInsets.only(bottom: 12),
              child: AlertBox.info('Upload a driver package to the library below before adding a printer.'),
            ),
          if (state.printers.isEmpty)
            const EmptyPanel('No printers yet. Add one, or import the NinjaOne printer list.')
          else
            _PrintersTable(state: state),
          const SizedBox(height: 28),
          SectionHeader(
            title: 'Driver library',
            hints: const [
              HintText(
                'A zip of a driver\'s folder, with its INF inside, as the NinjaOne script\'s packages are. '
                'The import matches a printer\'s driver_package by this file name, so upload them '
                'under the names they have in NinjaOne.',
              ),
            ],
            actions: [
              PrimaryButton(
                label: 'Upload Driver Package',
                busy: state.busy,
                onPressed: () => _upload(context, bloc),
              ),
            ],
          ),
          if (state.driverPackages.isEmpty)
            const EmptyPanel('No driver packages yet.')
          else
            _DriversTable(state: state),
          const SizedBox(height: 28),
          SectionHeader(
            title: 'Office internet addresses',
            hints: const [
              HintText(
                'The addresses HTW\'s offices reach the internet from. Once any are here, a printer\'s network '
                'reaches a PC only while it checks in from one of them, so a PC at home on the same private '
                'range as an office does not get that office\'s printer. A PC on a printer\'s list gets it '
                'anywhere, as before.',
              ),
            ],
            actions: [
              PrimaryButton(
                key: const ValueKey('edit-office-addresses'),
                label: 'Edit Addresses',
                busy: state.busy,
                onPressed: () => _editOfficeAddresses(context, bloc, state.officeAddresses),
              ),
            ],
          ),
          if (state.officeAddresses.isEmpty)
            const EmptyPanel('None yet: a printer\'s network matches any PC whose own address is inside it.')
          else
            Wrap(
              spacing: 16,
              runSpacing: 6,
              children: [for (final address in state.officeAddresses) CodeText(address)],
            ),
        ],
      ],
    );
  }

  static Future<void> _edit(BuildContext context, PrintersBloc bloc, Printer? printer) async {
    bloc.add(const PrinterEditorOpened());
    await showDialog<void>(
      context: context,
      barrierDismissible: false,
      builder: (_) => BlocProvider.value(value: bloc, child: PrinterDialog(printer: printer)),
    );
  }

  static Future<void> _editOfficeAddresses(BuildContext context, PrintersBloc bloc, List<String> current) async {
    final addresses = await showDialog<List<String>>(
      context: context,
      barrierDismissible: false,
      builder: (_) => _OfficeAddressesDialog(current: current),
    );
    if (addresses != null) bloc.add(PrinterOfficeAddressesSaved(addresses));
  }

  static Future<void> _import(BuildContext context, PrintersBloc bloc) async {
    final count = await showDialog<int>(
      context: context,
      barrierDismissible: false,
      builder: (_) => const PrinterImportDialog(),
    );
    if (count != null) bloc.add(PrintersImported(count));
  }

  /// Opens the browser's picker straight from the click (it needs the user's gesture), then hands the
  /// zip to the bloc. The server checks it is a zip; the picker's filter only steers the dialog.
  static Future<void> _upload(BuildContext context, PrintersBloc bloc) async {
    final PickedFile? picked;
    try {
      picked = await locator<FilePicker>().pickNamed(
        accept: '.zip,application/zip,application/x-zip-compressed',
        maxBytes: printerDriverPackageMaxBytes,
      );
    } on FileTooLargeException {
      if (context.mounted) {
        ScaffoldMessenger.maybeOf(context)?.showSnackBar(
          const SnackBar(content: Text('A driver package is at most 200 MB.')),
        );
      }
      return;
    }
    if (picked != null) bloc.add(PrinterDriverUploaded(picked.name, picked.bytes));
  }
}

// ---------------------------------------------------------------------------------------------
// Printers
// ---------------------------------------------------------------------------------------------

class _PrintersTable extends StatelessWidget {
  const _PrintersTable({required this.state});

  final PrintersState state;

  @override
  Widget build(BuildContext context) {
    final bloc = context.read<PrintersBloc>();
    final onOffWidth = [
      StatusChip.widthFor(context, 'On'),
      StatusChip.widthFor(context, 'Off'),
    ].reduce((a, b) => a > b ? a : b);

    return KintsugiTable(
      // Eleven columns, four of them counts. Below this the networks cell's CIDRs wrap mid-address.
      minWidth: 1320,
      columns: [
        const TableColumnSpec(label: 'Name', width: FlexColumnWidth(1.4)),
        const TableColumnSpec(label: 'Office', width: FlexColumnWidth(1)),
        const TableColumnSpec(label: 'Address', width: FlexColumnWidth(1.1)),
        const TableColumnSpec(label: 'Driver Package', width: FlexColumnWidth(1.4)),
        const TableColumnSpec(label: 'Networks', width: FlexColumnWidth(1.2)),
        TableColumnSpec(label: 'On', width: TableColumnSpec.forContent(onOffWidth)),
        const TableColumnSpec(label: 'Applies To', width: FixedColumnWidth(90), alignRight: true),
        const TableColumnSpec(label: 'Installed', width: FixedColumnWidth(90), alignRight: true),
        const TableColumnSpec(label: 'Failed', width: FixedColumnWidth(76), alignRight: true),
        const TableColumnSpec(label: 'Pending', width: FixedColumnWidth(84), alignRight: true),
        const TableColumnSpec(label: 'Actions', width: FixedColumnWidth(150)),
      ],
      rows: [
        for (final printer in state.printers)
          KintsugiTableRow(
            key: ValueKey('printer-${printer.id}'),
            cells: [
              Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                mainAxisSize: MainAxisSize.min,
                children: [
                  Text(printer.name),
                  if (printer.assignedHostNames.isNotEmpty)
                    HintText(
                      printer.assignedHostNames.length == 1
                          ? 'and 1 listed PC'
                          : 'and ${printer.assignedHostNames.length} listed PCs',
                    ),
                ],
              ),
              printer.office == null ? const NoValue() : Text(printer.office!),
              CodeText(printer.address),
              Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                mainAxisSize: MainAxisSize.min,
                children: [
                  Text(printer.driverPackageFileName.isEmpty ? 'missing' : printer.driverPackageFileName),
                  CodeText(printer.driverName, size: 11.5, muted: true),
                ],
              ),
              printer.networks.isEmpty
                  ? const NoValue()
                  : Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      mainAxisSize: MainAxisSize.min,
                      children: [for (final network in printer.networks) CodeText(network, size: 12)],
                    ),
              printer.networks.isEmpty
                  ? const NoValue()
                  : printer.networksActive
                      ? const StatusChip('On', statusKey: 'up-to-date')
                      : const StatusChip('Off', statusKey: 'review-sign'),
              _Count(printer.appliesTo, key: ValueKey('applies-${printer.id}')),
              _Count(printer.installed, key: ValueKey('installed-${printer.id}')),
              _Count(printer.failed, alert: true, key: ValueKey('failed-${printer.id}')),
              _Count(printer.pending, key: ValueKey('pending-${printer.id}')),
              Row(
                mainAxisSize: MainAxisSize.min,
                children: [
                  IconActionButton(
                    icon: state.expandedId == printer.id ? Icons.expand_less : Icons.expand_more,
                    tooltip: 'Show the PCs ${printer.name} applies to',
                    onPressed: () => bloc.add(PrinterRowToggled(printer.id)),
                  ),
                  IconActionButton(
                    key: ValueKey('edit-${printer.id}'),
                    icon: Icons.edit_outlined,
                    tooltip: 'Edit ${printer.name}',
                    onPressed: state.busy ? null : () => _PrintersView._edit(context, bloc, printer),
                  ),
                  IconActionButton(
                    key: ValueKey('delete-${printer.id}'),
                    icon: Icons.delete_outline,
                    danger: true,
                    tooltip: 'Delete ${printer.name}',
                    onPressed: state.busy ? null : () => _confirmDelete(context, printer),
                  ),
                ],
              ),
            ],
            expanded: state.expandedId == printer.id ? _PrinterHosts(state: state) : null,
          ),
      ],
    );
  }

  static Future<void> _confirmDelete(BuildContext context, Printer printer) async {
    final bloc = context.read<PrintersBloc>();
    final confirmed = await confirmPrinterAction(
      context,
      title: 'Delete ${printer.name}?',
      message: 'Every PC that has this printer removes its queue at its next hourly check-in, '
          '${printer.appliesTo == 1 ? '1 PC' : '${printer.appliesTo} PCs'} as things stand. '
          'Adding it again later puts it back.',
      action: 'Delete',
    );
    if (confirmed) bloc.add(PrinterDeleted(printer.id));
  }
}

class _Count extends StatelessWidget {
  const _Count(this.count, {super.key, this.alert = false});

  final int count;
  final bool alert;

  @override
  Widget build(BuildContext context) =>
      Align(alignment: Alignment.centerRight, child: CountBadge(count, alert: alert && count > 0));
}

/// A printer's row opened: the PCs it is served to, why, and what each last said.
class _PrinterHosts extends StatelessWidget {
  const _PrinterHosts({required this.state});

  final PrintersState state;

  @override
  Widget build(BuildContext context) {
    if (state.hostsError case final error?) return AlertBox.error(error);
    final hosts = state.hosts;
    if (hosts == null) return const HintText('Loading the PCs...');
    if (hosts.isEmpty) {
      return const HintText(
        'No PC gets this printer yet. Add PCs to its list, or switch its networks on.',
      );
    }

    final chipWidth = [
      for (final s in PrinterInstallState.values) StatusChip.widthFor(context, s.label),
      StatusChip.widthFor(context, 'Pending'),
    ].reduce((a, b) => a > b ? a : b);

    return KintsugiTable(
      minWidth: 900,
      columns: [
        const TableColumnSpec(label: 'PC', width: FlexColumnWidth(1.2)),
        const TableColumnSpec(label: 'Address', width: FlexColumnWidth(1)),
        const TableColumnSpec(label: 'Match', width: FixedColumnWidth(110)),
        TableColumnSpec(label: 'State', width: TableColumnSpec.forContent(chipWidth)),
        const TableColumnSpec(label: 'Detail', width: FlexColumnWidth(2.4)),
        const TableColumnSpec(label: 'Reported', width: FixedColumnWidth(140)),
      ],
      rows: [
        for (final host in hosts)
          KintsugiTableRow(
            key: ValueKey('printer-host-${host.hostId}'),
            cells: [
              LinkText(label: host.hostname, onTap: () => context.go(Routes.hostActivity(host.hostId))),
              host.ipAddress == null ? const NoValue() : CodeText(host.ipAddress!),
              Text(host.match?.label ?? 'Unknown'),
              printerStateChip(host.state),
              host.detail == null ? const NoValue() : Text(host.detail!),
              host.reportedUtc == null ? const NoValue() : LocalTimestamp(host.reportedUtc),
            ],
          ),
      ],
    );
  }
}

/// A PC's state for one printer: installed, failed, or not reported yet.
StatusChip printerStateChip(PrinterInstallState? state) =>
    state == null ? const StatusChip('Pending', statusKey: 'unknown') : StatusChip(state.label, statusKey: state.statusKey);

// ---------------------------------------------------------------------------------------------
// Driver library
// ---------------------------------------------------------------------------------------------

class _DriversTable extends StatelessWidget {
  const _DriversTable({required this.state});

  final PrintersState state;

  @override
  Widget build(BuildContext context) => KintsugiTable(
        minWidth: 860,
        columns: const [
          TableColumnSpec(label: 'File Name', width: FlexColumnWidth(2)),
          TableColumnSpec(label: 'Size', width: FixedColumnWidth(100), alignRight: true),
          TableColumnSpec(label: 'Uploaded By', width: FlexColumnWidth(1.4)),
          TableColumnSpec(label: 'Used By', width: FixedColumnWidth(90), alignRight: true),
          TableColumnSpec(label: 'Actions', width: FixedColumnWidth(90)),
        ],
        rows: [
          for (final package in state.driverPackages)
            KintsugiTableRow(
              key: ValueKey('driver-${package.id}'),
              cells: [
                Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    Text(package.fileName),
                    CodeText(package.sha256, size: 11, muted: true),
                  ],
                ),
                Align(alignment: Alignment.centerRight, child: Text(formatPackageSize(package.sizeBytes))),
                Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    Text(package.uploadedBy ?? 'unknown'),
                    LocalTimestamp(package.uploadedUtc),
                  ],
                ),
                Align(
                  alignment: Alignment.centerRight,
                  child: CountBadge(package.usedBy, key: ValueKey('used-by-${package.id}')),
                ),
                IconActionButton(
                  key: ValueKey('delete-driver-${package.id}'),
                  icon: Icons.delete_outline,
                  danger: true,
                  tooltip: package.usedBy == 0
                      ? 'Delete ${package.fileName}'
                      : 'Delete ${package.fileName} (refused while a printer uses it)',
                  onPressed: state.busy ? null : () => _confirmDelete(context, package),
                ),
              ],
            ),
        ],
      );

  static Future<void> _confirmDelete(BuildContext context, PrinterDriverPackage package) async {
    final bloc = context.read<PrintersBloc>();
    final confirmed = await confirmPrinterAction(
      context,
      title: 'Delete ${package.fileName}?',
      message: 'It is removed from the library. PCs that already installed the driver keep it. '
          'The server refuses while a printer uses this package.',
      action: 'Delete',
    );
    if (confirmed) bloc.add(PrinterDriverDeleted(package.id));
  }
}

// ---------------------------------------------------------------------------------------------
// Office internet addresses
// ---------------------------------------------------------------------------------------------

/// One address or network per line. The server checks each; a refusal shows on the page, saving none.
class _OfficeAddressesDialog extends StatefulWidget {
  const _OfficeAddressesDialog({required this.current});

  final List<String> current;

  @override
  State<_OfficeAddressesDialog> createState() => _OfficeAddressesDialogState();
}

class _OfficeAddressesDialogState extends State<_OfficeAddressesDialog> {
  late final _addresses = TextEditingController(text: widget.current.join('\n'));

  @override
  void dispose() {
    _addresses.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
        backgroundColor: context.palette.surface,
        shape: RoundedRectangleBorder(
          borderRadius: BorderRadius.circular(6),
          side: BorderSide(color: context.palette.border),
        ),
        title: Text('Office internet addresses', style: Theme.of(context).textTheme.titleLarge),
        content: SizedBox(
          width: 460,
          child: LabelledField(
            label: 'Addresses',
            hints: const [
              HintText('One per line: an address such as 203.0.113.7, or a network such as 203.0.113.0/28. '
                  'Leave it empty to match on a printer\'s network alone.'),
            ],
            child: KintsugiTextField(
              key: const ValueKey('office-addresses'),
              controller: _addresses,
              minLines: 4,
              maxLines: 10,
            ),
          ),
        ),
        actions: [
          SecondaryButton(label: 'Cancel', onPressed: () => Navigator.of(context).pop()),
          PrimaryButton(
            key: const ValueKey('office-addresses-save'),
            label: 'Save',
            onPressed: () => Navigator.of(context).pop([
              for (final line in _addresses.text.split(RegExp(r'[\n,]')))
                if (line.trim().isNotEmpty) line.trim(),
            ]),
          ),
        ],
      );
}

/// "1.2 MB", in the server's units (`PrinterDriverPackage.MaxBytes` is 200 * 1000 * 1000).
String formatPackageSize(int bytes) {
  if (bytes >= 1000 * 1000) return '${(bytes / 1000 / 1000).toStringAsFixed(1)} MB';
  if (bytes >= 1000) return '${(bytes / 1000).toStringAsFixed(0)} KB';
  return '$bytes B';
}

/// The confirmation the Printers screen asks before a delete.
Future<bool> confirmPrinterAction(
  BuildContext context, {
  required String title,
  required String message,
  required String action,
}) async =>
    await showDialog<bool>(
      context: context,
      builder: (dialogContext) => AlertDialog(
        backgroundColor: dialogContext.palette.surface,
        shape: RoundedRectangleBorder(
          borderRadius: BorderRadius.circular(6),
          side: BorderSide(color: dialogContext.palette.border),
        ),
        title: Text(title, style: Theme.of(dialogContext).textTheme.titleLarge),
        content: SizedBox(width: 460, child: HintText(message)),
        actions: [
          SecondaryButton(label: 'Cancel', onPressed: () => Navigator.of(dialogContext).pop(false)),
          PrimaryButton(label: action, onPressed: () => Navigator.of(dialogContext).pop(true)),
        ],
      ),
    ) ??
    false;
