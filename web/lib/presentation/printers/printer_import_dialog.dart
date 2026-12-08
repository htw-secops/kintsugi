import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/platform/file_picker.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/printer.dart';
import '../../domain/usecases/printer_usecases.dart';
import 'printer_import_cubit.dart';
import 'printers_screen.dart' show printerNetworksOffNote;

/// The one-off import of the NinjaOne printer script's `printer-config.json`.
///
/// The file is picked (read in the browser) or pasted, and a dry run always comes first: it lists each
/// printer with its office, network and driver package, and the reason for any it would skip. Import
/// is enabled only for exactly the text and test PCs that dry run was for. Pops the number imported,
/// or null when nothing was.
class PrinterImportDialog extends StatelessWidget {
  const PrinterImportDialog({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => PrinterImportCubit(locator<ImportPrinters>()),
        child: const _ImportView(),
      );
}

class _ImportView extends StatefulWidget {
  const _ImportView();

  @override
  State<_ImportView> createState() => _ImportViewState();
}

class _ImportViewState extends State<_ImportView> {
  final _json = TextEditingController();
  final _hostNames = TextEditingController();
  String? _fileName;
  String? _pickError;

  @override
  void initState() {
    super.initState();
    _json.addListener(() => setState(() {}));
    _hostNames.addListener(() => setState(() {}));
  }

  @override
  void dispose() {
    _json.dispose();
    _hostNames.dispose();
    super.dispose();
  }

  PrinterImportInput get _input => PrinterImportInput(json: _json.text, hostNames: _hostNames.text);

  Future<void> _pick() async {
    try {
      final picked = await locator<FilePicker>()
          .pickText(maxBytes: printerImportMaxBytes, accept: '.json,application/json');
      if (picked == null || !mounted) return;
      setState(() {
        _fileName = picked.name;
        _pickError = null;
        _json.text = picked.text;
      });
    } on FileTooLargeException {
      if (mounted) setState(() => _pickError = 'That file is over 1 MB; NinjaOne\'s printer list is far smaller.');
    }
  }

  @override
  Widget build(BuildContext context) => BlocBuilder<PrinterImportCubit, PrinterImportState>(
        builder: (context, state) {
          final cubit = context.read<PrinterImportCubit>();
          final input = _input;
          final result = state.result;
          final stale = result != null && result.dryRun && state.resultFor != input;

          return AlertDialog(
            backgroundColor: context.palette.surface,
            shape: RoundedRectangleBorder(
              borderRadius: BorderRadius.circular(6),
              side: BorderSide(color: context.palette.border),
            ),
            title: Text('Import from NinjaOne', style: Theme.of(context).textTheme.titleLarge),
            content: SizedBox(
              width: 900,
              child: SingleChildScrollView(
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    const HintText(
                      'Brings in each printer in the NinjaOne printer script\'s printer-config.json, with its '
                      'office network. Upload the driver packages it names first: a printer whose package is '
                      'not in the library is skipped. So is one whose name is already taken.',
                    ),
                    const SizedBox(height: 6),
                    const HintText(printerNetworksOffNote),
                    const SizedBox(height: 14),
                    if (!state.imported) ...[
                      LabelledField(
                        label: 'printer-config.json',
                        hints: [
                          HintText(_fileName == null ? 'Choose the file, or paste its text.' : 'From $_fileName.'),
                          if (_pickError case final error?) HintText(error),
                        ],
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.start,
                          children: [
                            KintsugiTextField(
                              key: const ValueKey('import-json'),
                              controller: _json,
                              minLines: 4,
                              maxLines: 8,
                              enabled: !state.running,
                            ),
                            const SizedBox(height: 8),
                            SecondaryButton(
                              label: 'Choose File',
                              onPressed: state.running ? null : _pick,
                            ),
                          ],
                        ),
                      ),
                      const SizedBox(height: 12),
                      LabelledField(
                        label: 'Test PCs',
                        hints: const [
                          HintText(
                            'Optional. Host names, one per line: every imported printer is put on these PCs\' '
                            'list, so you can try them before any network is switched on.',
                          ),
                        ],
                        child: KintsugiTextField(
                          key: const ValueKey('import-hosts'),
                          controller: _hostNames,
                          minLines: 2,
                          maxLines: 4,
                          enabled: !state.running,
                        ),
                      ),
                      const SizedBox(height: 12),
                    ],
                    if (state.error case final error?) ...[
                      AlertBox.error(error, key: const ValueKey('import-error')),
                      const SizedBox(height: 12),
                    ],
                    if (result != null) ...[
                      if (stale)
                        const AlertBox.info('The file or the test PCs changed since this dry run. Run it again '
                            'before importing.')
                      else
                        AlertBox(
                          _summary(result),
                          key: const ValueKey('import-summary'),
                          kind: result.dryRun ? AlertKind.info : AlertKind.success,
                        ),
                      const SizedBox(height: 8),
                      _Rows(result: result),
                    ],
                  ],
                ),
              ),
            ),
            actions: state.imported
                ? [
                    PrimaryButton(
                      label: 'Close',
                      onPressed: () => Navigator.of(context).pop(result!.importable),
                    ),
                  ]
                : [
                    SecondaryButton(
                      label: 'Cancel',
                      onPressed: state.running ? null : () => Navigator.of(context).pop(),
                    ),
                    SecondaryButton(
                      key: const ValueKey('import-dry-run'),
                      label: 'Dry Run',
                      busy: state.running,
                      onPressed: input.isEmpty || state.running ? null : () => cubit.dryRun(input),
                    ),
                    PrimaryButton(
                      key: const ValueKey('import-run'),
                      label: 'Import',
                      busy: state.running,
                      onPressed: state.canImport(input) ? () => cubit.import(input) : null,
                    ),
                  ],
          );
        },
      );

  static String _summary(PrinterImportResult result) {
    final count = result.importable;
    final skipped = result.rows.length - count;
    final printers = count == 1 ? '1 printer' : '$count printers';
    final rest = skipped == 0 ? '' : ', and $skipped skipped as below';
    return result.dryRun
        ? 'Nothing is saved yet. Import would add $printers$rest.'
        : 'Imported $printers$rest. Their networks are off.';
  }
}

class _Rows extends StatelessWidget {
  const _Rows({required this.result});

  final PrinterImportResult result;

  @override
  Widget build(BuildContext context) {
    if (result.rows.isEmpty) return const HintText('The file lists no printers.');
    final ok = result.dryRun ? 'Would import' : 'Imported';
    final chipWidth = [
      StatusChip.widthFor(context, ok),
      StatusChip.widthFor(context, 'Skipped'),
    ].reduce((a, b) => a > b ? a : b);

    return KintsugiTable(
      minWidth: 840,
      columns: [
        const TableColumnSpec(label: 'Name', width: FlexColumnWidth(1.3)),
        const TableColumnSpec(label: 'Office', width: FlexColumnWidth(1)),
        const TableColumnSpec(label: 'Network', width: FlexColumnWidth(1)),
        const TableColumnSpec(label: 'Driver Package', width: FlexColumnWidth(1.4)),
        TableColumnSpec(label: 'Outcome', width: TableColumnSpec.forContent(chipWidth)),
        const TableColumnSpec(label: 'Why Skipped', width: FlexColumnWidth(2)),
      ],
      rows: [
        for (final (index, row) in result.rows.indexed)
          KintsugiTableRow(
            key: ValueKey('import-row-$index'),
            cells: [
              row.name.isEmpty ? const NoValue() : Text(row.name),
              row.office == null ? const NoValue() : Text(row.office!),
              row.network == null ? const NoValue() : CodeText(row.network!),
              row.driverPackage == null ? const NoValue() : Text(row.driverPackage!),
              row.skipped == null
                  ? StatusChip(ok, statusKey: 'up-to-date')
                  : const StatusChip('Skipped', statusKey: 'review-sign'),
              row.skipped == null ? const NoValue() : Text(row.skipped!),
            ],
          ),
      ],
    );
  }
}
