import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/printer.dart';
import 'printers_bloc.dart';
import 'printers_screen.dart' show printerNetworksOffNote;

/// Adds a printer ([printer] null) or edits one: every `SavePrinterRequest` field.
///
/// Sends [PrinterSaved] to the [PrintersBloc] above it and stays open until the server accepts the
/// save, closing when [PrintersState.savedCount] moves. A refusal leaves everything as typed, with the
/// server's field errors under their boxes and anything else (a name already taken, a driver package
/// deleted meanwhile, an address the rules refuse) above them.
class PrinterDialog extends StatefulWidget {
  const PrinterDialog({super.key, this.printer});

  final Printer? printer;

  @override
  State<PrinterDialog> createState() => _PrinterDialogState();
}

class _PrinterDialogState extends State<PrinterDialog> {
  late final Printer? _p = widget.printer;
  late final _name = TextEditingController(text: _p?.name ?? '');
  late final _address = TextEditingController(text: _p?.address ?? '');
  late final _driverName = TextEditingController(text: _p?.driverName ?? '');
  late final _office = TextEditingController(text: _p?.office ?? '');
  late final _replaces = TextEditingController(text: (_p?.replaces ?? const []).join('\n'));
  late final _networks = TextEditingController(text: (_p?.networks ?? const []).join('\n'));
  late final _hostNames = TextEditingController(text: (_p?.assignedHostNames ?? const []).join('\n'));
  late final _printDefaults = TextEditingController(text: _p?.printDefaults ?? '');

  late String? _driverPackageId = _p?.driverPackageId;
  late bool _color = _p?.color ?? false;

  // A new printer defaults to what the NinjaOne import does: two-sided on the long edge, A4, no secure
  // print. An edited one keeps what it has, and a value this client does not know stays empty until
  // chosen rather than being saved as a guess.
  late PrinterDuplex? _duplex = _p == null ? PrinterDuplex.twoSidedLongEdge : _p.duplex;
  late String? _paper = _p == null ? 'A4' : (printerPaperSizes.contains(_p.paper) ? _p.paper : null);
  late PrinterSecurePrint? _securePrint = _p == null ? PrinterSecurePrint.none : _p.securePrint;
  late bool _networksActive = _p?.networksActive ?? false;

  /// [PrintersState.savedCount] when Save was last pressed; null before then.
  int? _savedCountAtSubmit;

  @override
  void initState() {
    super.initState();
    for (final c in [_name, _address, _driverName]) {
      c.addListener(() => setState(() {}));
    }
  }

  @override
  void dispose() {
    for (final c in [_name, _address, _driverName, _office, _replaces, _networks, _hostNames, _printDefaults]) {
      c.dispose();
    }
    super.dispose();
  }

  static List<String> _lines(TextEditingController c) => [
        for (final line in c.text.split(RegExp(r'[\n,]')))
          if (line.trim().isNotEmpty) line.trim(),
      ];

  bool get _complete =>
      _name.text.trim().isNotEmpty &&
      _address.text.trim().isNotEmpty &&
      _driverName.text.trim().isNotEmpty &&
      _driverPackageId != null &&
      _duplex != null &&
      _paper != null &&
      _securePrint != null;

  PrinterDraft _draft() {
    final office = _office.text.trim();
    final printDefaults = _printDefaults.text.trim();
    return PrinterDraft(
      name: _name.text.trim(),
      address: _address.text.trim(),
      driverPackageId: _driverPackageId!,
      driverName: _driverName.text.trim(),
      color: _color,
      duplex: _duplex!,
      paper: _paper!,
      securePrint: _securePrint!,
      replaces: _lines(_replaces),
      office: office.isEmpty ? null : office,
      networks: _lines(_networks),
      networksActive: _networksActive,
      hostNames: _lines(_hostNames),
      printDefaults: printDefaults.isEmpty ? null : printDefaults,
    );
  }

  void _save(PrintersState state) {
    _savedCountAtSubmit = state.savedCount;
    context.read<PrintersBloc>().add(PrinterSaved(_p?.id, _draft()));
  }

  @override
  Widget build(BuildContext context) => BlocConsumer<PrintersBloc, PrintersState>(
        listenWhen: (before, after) => before.savedCount != after.savedCount,
        listener: (context, state) {
          final submitted = _savedCountAtSubmit;
          if (submitted != null && state.savedCount > submitted) Navigator.of(context).pop();
        },
        builder: (context, state) {
          String? errorOf(String field) => state.saveFieldErrors[field]?.join(' ');
          final packages = state.driverPackages;
          // A package that has since gone from the library still shows, so the dialog never quietly
          // swaps it for another; the server answers 404 if it is saved that way.
          final packageIds = <String?>[
            for (final p in packages) p.id,
            if (_driverPackageId != null && packages.every((p) => p.id != _driverPackageId)) _driverPackageId,
          ];
          String packageLabel(String? id) {
            final match = packages.where((p) => p.id == id);
            if (match.isNotEmpty) return match.first.fileName;
            return _p?.driverPackageFileName.isNotEmpty == true ? '${_p!.driverPackageFileName} (gone)' : '';
          }

          return AlertDialog(
            backgroundColor: context.palette.surface,
            shape: RoundedRectangleBorder(
              borderRadius: BorderRadius.circular(6),
              side: BorderSide(color: context.palette.border),
            ),
            title: Text(_p == null ? 'Add Printer' : 'Edit ${_p.name}', style: Theme.of(context).textTheme.titleLarge),
            content: SizedBox(
              width: 760,
              child: SingleChildScrollView(
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    if (state.saveError case final error?) ...[
                      AlertBox.error(error, key: const ValueKey('printer-save-error')),
                      const SizedBox(height: 12),
                    ],
                    _Pair(
                      LabelledField(
                        label: 'Name',
                        hints: const [HintText('The queue name PCs see. Renaming puts the old name under Replaces.')],
                        child: KintsugiTextField(
                          key: const ValueKey('printer-name'),
                          controller: _name,
                          errorText: errorOf('name'),
                        ),
                      ),
                      LabelledField(
                        label: 'Address',
                        hints: const [HintText('The printer\'s IP address or DNS name.')],
                        child: KintsugiTextField(
                          key: const ValueKey('printer-address'),
                          controller: _address,
                          hintText: '192.0.2.10',
                          errorText: errorOf('address'),
                        ),
                      ),
                    ),
                    _Pair(
                      LabelledField(
                        label: 'Driver package',
                        hints: [
                          if (errorOf('driverpackageid') case final error?) _FieldError(error),
                        ],
                        child: KintsugiDropdown<String?>(
                          key: const ValueKey('printer-driver-package'),
                          value: _driverPackageId,
                          items: packageIds,
                          labelOf: packageLabel,
                          onChanged: state.busy ? null : (id) => setState(() => _driverPackageId = id),
                        ),
                      ),
                      LabelledField(
                        label: 'Windows driver name',
                        hints: const [HintText('Exactly as the INF names it, as Get-PrinterDriver shows it.')],
                        child: KintsugiTextField(
                          key: const ValueKey('printer-driver-name'),
                          controller: _driverName,
                          errorText: errorOf('drivername'),
                        ),
                      ),
                    ),
                    _Pair(
                      LabelledField(
                        label: 'Duplex',
                        hints: [if (errorOf('duplex') case final error?) _FieldError(error)],
                        child: KintsugiDropdown<PrinterDuplex?>(
                          key: const ValueKey('printer-duplex'),
                          value: _duplex,
                          items: <PrinterDuplex?>[...PrinterDuplex.values],
                          labelOf: (d) => d?.label ?? '',
                          onChanged: state.busy ? null : (d) => setState(() => _duplex = d),
                        ),
                      ),
                      LabelledField(
                        label: 'Paper',
                        hints: [if (errorOf('paper') case final error?) _FieldError(error)],
                        child: KintsugiDropdown<String?>(
                          key: const ValueKey('printer-paper'),
                          value: _paper,
                          items: <String?>[...printerPaperSizes],
                          labelOf: (p) => p ?? '',
                          onChanged: state.busy ? null : (p) => setState(() => _paper = p),
                        ),
                      ),
                    ),
                    _Pair(
                      LabelledField(
                        label: 'Secure print',
                        hints: [
                          const HintText('Holds each job at the printer until the person releases it there.'),
                          if (errorOf('secureprint') case final error?) _FieldError(error),
                        ],
                        child: KintsugiDropdown<PrinterSecurePrint?>(
                          key: const ValueKey('printer-secure-print'),
                          value: _securePrint,
                          items: <PrinterSecurePrint?>[...PrinterSecurePrint.values],
                          labelOf: (s) => s?.label ?? '',
                          onChanged: state.busy ? null : (s) => setState(() => _securePrint = s),
                        ),
                      ),
                      Padding(
                        padding: const EdgeInsets.only(top: 18),
                        child: KintsugiCheckbox(
                          key: const ValueKey('printer-color'),
                          label: 'Print in colour by default (otherwise greyscale)',
                          value: _color,
                          onChanged: (v) {
                            if (!state.busy) setState(() => _color = v);
                          },
                        ),
                      ),
                    ),
                    LabelledField(
                      label: 'Print defaults',
                      hints: [
                        HintText(
                          'Optional. For a setting the boxes above cannot reach, such as Fujifilm\'s Job Type. On a PC '
                          'with this driver, set the queue\'s Printing Defaults as an administrator, then run '
                          "(Get-PrintConfiguration -PrinterName '${_name.text.trim().isEmpty ? '<name>' : _name.text.trim()}')"
                          '.PrintTicketXML | Set-Clipboard in PowerShell and paste here. They replace duplex, paper and '
                          'colour on every PC that has this driver.',
                        ),
                      ],
                      child: KintsugiTextField(
                        key: const ValueKey('printer-print-defaults'),
                        controller: _printDefaults,
                        hintText: '<psf:PrintTicket ...>',
                        minLines: 2,
                        maxLines: 4,
                        errorText: errorOf('printdefaults'),
                      ),
                    ),
                    const SizedBox(height: 12),
                    _Pair(
                      LabelledField(
                        label: 'Office',
                        hints: const [HintText('A label for this screen. Optional.')],
                        child: KintsugiTextField(
                          key: const ValueKey('printer-office'),
                          controller: _office,
                          errorText: errorOf('office'),
                        ),
                      ),
                      LabelledField(
                        label: 'Replaces',
                        hints: const [
                          HintText(
                            'Old queue names this printer replaces, one per line. Each PC removes them only once '
                            'this printer is installed.',
                          ),
                        ],
                        child: KintsugiTextField(
                          key: const ValueKey('printer-replaces'),
                          controller: _replaces,
                          minLines: 2,
                          maxLines: 5,
                          errorText: errorOf('replaces'),
                        ),
                      ),
                    ),
                    const SizedBox(height: 8),
                    const SubHeadingTight('Which PCs get it'),
                    const SizedBox(height: 4),
                    const HintText(printerNetworksOffNote),
                    const SizedBox(height: 10),
                    _Pair(
                      LabelledField(
                        label: 'Networks',
                        hints: const [
                          HintText(
                            'The office\'s networks, one per line, e.g. 192.0.2.0/24. A PC whose address is '
                            'inside one gets the printer.',
                          ),
                        ],
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.stretch,
                          children: [
                            KintsugiTextField(
                              key: const ValueKey('printer-networks'),
                              controller: _networks,
                              minLines: 2,
                              maxLines: 5,
                              errorText: errorOf('networks'),
                            ),
                            KintsugiCheckbox(
                              key: const ValueKey('printer-networks-active'),
                              label: 'Networks switched on',
                              value: _networksActive,
                              onChanged: (v) {
                                if (!state.busy) setState(() => _networksActive = v);
                              },
                            ),
                            if (errorOf('networksactive') case final error?) _FieldError(error),
                          ],
                        ),
                      ),
                      LabelledField(
                        label: 'And these PCs',
                        hints: const [
                          HintText(
                            'Host names, one per line, wherever they are. Each must be a registered Windows '
                            'PC, or nothing is saved.',
                          ),
                        ],
                        child: KintsugiTextField(
                          key: const ValueKey('printer-hosts'),
                          controller: _hostNames,
                          minLines: 3,
                          maxLines: 8,
                          errorText: errorOf('hostnames'),
                        ),
                      ),
                    ),
                  ],
                ),
              ),
            ),
            actions: [
              SecondaryButton(
                label: 'Cancel',
                onPressed: state.busy ? null : () => Navigator.of(context).pop(),
              ),
              PrimaryButton(
                key: const ValueKey('printer-save'),
                label: _p == null ? 'Add' : 'Save',
                busy: state.busy,
                onPressed: _complete ? () => _save(state) : null,
              ),
            ],
          );
        },
      );
}

/// Two fields side by side, the dialog's one layout.
class _Pair extends StatelessWidget {
  const _Pair(this.left, this.right);

  final Widget left;
  final Widget right;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.only(bottom: 12),
        child: Row(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Expanded(child: left),
            const SizedBox(width: 16),
            Expanded(child: right),
          ],
        ),
      );
}

/// A server field error under a control that has no `errorText` of its own (a dropdown, a checkbox).
class _FieldError extends StatelessWidget {
  const _FieldError(this.message);

  final String message;

  @override
  Widget build(BuildContext context) =>
      Text(message, style: Theme.of(context).textTheme.bodySmall?.copyWith(color: context.palette.red));
}
