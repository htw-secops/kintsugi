import 'package:flutter/material.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/platform/file_saver.dart';
import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/host.dart';
import 'hosts_export.dart';

/// "Export data": saves the hosts the table is showing (filters and sort applied) as CSV, JSON, SQL or PDF.
/// It is made in the browser from the list the page already holds, so nothing new is asked of the server.
Future<void> showHostsExportDialog(BuildContext context, {required List<HostSummary> hosts}) =>
    showDialog<void>(context: context, builder: (_) => _HostsExportDialog(hosts: hosts));

class _HostsExportDialog extends StatefulWidget {
  const _HostsExportDialog({required this.hosts});

  /// The hosts as the table lists them.
  final List<HostSummary> hosts;

  @override
  State<_HostsExportDialog> createState() => _HostsExportDialogState();
}

class _HostsExportDialogState extends State<_HostsExportDialog> {
  var _format = HostExportFormat.csv;
  var _rows = 500;
  final _columns = {for (final c in HostExportColumn.values) if (c.onByDefault) c};
  var _saving = false;
  String? _message;
  var _failed = false;

  Future<void> _export() async {
    if (_columns.isEmpty) {
      setState(() {
        _failed = true;
        _message = 'Choose at least one column.';
      });
      return;
    }
    setState(() {
      _saving = true;
      _message = null;
    });
    try {
      final now = DateTime.now();
      final bytes = await buildHostExport(_format, widget.hosts, _columns, _rows, now: now);
      final name = 'hosts-${DateFormat('yyyy-MM-dd').format(now)}.${_format.extension}';
      await locator<FileSaver>().save(bytes, name, mimeType: _format.mimeType);
      if (mounted) {
        setState(() {
          _failed = false;
          _message = 'Saved $name. It was made in this browser; nothing was sent anywhere.';
        });
      }
    } on Object catch (error) {
      if (mounted) {
        setState(() {
          _failed = true;
          _message = 'Could not make the file: $error';
        });
      }
    } finally {
      if (mounted) setState(() => _saving = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final count = widget.hosts.length < _rows ? widget.hosts.length : _rows;

    Widget choices<T>(List<T> items, T value, String Function(T) label, ValueChanged<T> onPick, String keyPrefix) => Wrap(
          spacing: 8,
          runSpacing: 8,
          children: [
            for (final item in items)
              ChoiceChip(
                key: Key('$keyPrefix-${label(item)}'),
                label: Text(label(item)),
                selected: item == value,
                onSelected: _saving ? null : (_) => onPick(item),
              ),
          ],
        );

    return AlertDialog(
      backgroundColor: palette.surface,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(6),
        side: BorderSide(color: palette.border),
      ),
      title: Text('Export data', style: Theme.of(context).textTheme.titleLarge),
      content: SizedBox(
        width: 520,
        child: SingleChildScrollView(
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              const _SectionLabel('Format'),
              choices(HostExportFormat.values, _format, (f) => f.label, (f) => setState(() => _format = f), 'export-format'),
              const SizedBox(height: 4),
              HintText(_format.hint),
              const SizedBox(height: 14),
              const _SectionLabel('Rows'),
              choices(hostExportRowChoices, _rows, (r) => '$r rows', (r) => setState(() => _rows = r), 'export-rows'),
              const SizedBox(height: 14),
              Row(
                children: [
                  const Expanded(child: _SectionLabel('Information to include')),
                  TextButton(
                    key: const Key('export-all'),
                    onPressed: _saving ? null : () => setState(() => _columns.addAll(HostExportColumn.values)),
                    child: const Text('Select all'),
                  ),
                  TextButton(
                    key: const Key('export-none'),
                    onPressed: _saving ? null : () => setState(_columns.clear),
                    child: const Text('Clear'),
                  ),
                ],
              ),
              Wrap(
                children: [
                  for (final column in HostExportColumn.values)
                    SizedBox(
                      width: 240,
                      child: KintsugiCheckbox(
                        key: Key('export-column-${column.key}'),
                        label: column.label,
                        value: _columns.contains(column),
                        onChanged: (on) => setState(() => on ? _columns.add(column) : _columns.remove(column)),
                      ),
                    ),
                ],
              ),
              const SizedBox(height: 10),
              Text(
                'Exports the first $count of the ${widget.hosts.length} hosts the table is showing, with '
                '${_columns.length} of ${HostExportColumn.values.length} columns, as ${_format.label}.',
                key: const Key('export-summary'),
              ),
              const SizedBox(height: 4),
              const HintText('Full names and emails are never exported: User is the short name only. They stay behind '
                  '"Reveal name and email", which is recorded.'),
              if (_message != null) ...[
                const SizedBox(height: 10),
                Text(_message!, key: const Key('export-message'), style: TextStyle(color: _failed ? palette.red : palette.text)),
              ],
            ],
          ),
        ),
      ),
      actions: [
        SecondaryButton(label: 'Close', onPressed: () => Navigator.of(context).pop()),
        PrimaryButton(key: const Key('export-go'), label: 'Export', busy: _saving, onPressed: _export),
      ],
    );
  }
}

class _SectionLabel extends StatelessWidget {
  const _SectionLabel(this.text);

  final String text;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.only(bottom: 6),
        child: Text(text.toUpperCase(), style: AppTheme.label(color: context.palette.muted, size: 10)),
      );
}
