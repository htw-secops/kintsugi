import 'package:flutter/material.dart';
import 'package:intl/intl.dart';

import '../../domain/entities/autonomy.dart';

/// What the person typed. A null [targetDate] means none agreed; an empty [interimControl] means none stated.
typedef CveTreatmentInput = ({String owner, DateTime? targetDate, String? interimControl});

/// The form behind "Edit" on a CVE in the exposure report: who is accountable (required), the day it should be fixed by and
/// what protects devices until then. [onSave] and [onClear] do the work, so the form can be tested without a server; an
/// error they throw is shown in the form, which stays open.
class CveTreatmentDialog extends StatefulWidget {
  const CveTreatmentDialog({super.key, required this.row, required this.onSave, required this.onClear});

  final ExposureRow row;
  final Future<void> Function(CveTreatmentInput input) onSave;
  final Future<void> Function() onClear;

  @override
  State<CveTreatmentDialog> createState() => _CveTreatmentDialogState();
}

class _CveTreatmentDialogState extends State<CveTreatmentDialog> {
  late final _owner = TextEditingController(text: widget.row.owner ?? '');
  late final _control = TextEditingController(text: widget.row.interimControl ?? '');
  late DateTime? _target = widget.row.targetDate;
  String? _ownerError;
  String? _error;
  bool _busy = false;

  static const _maxOwner = 200;
  static const _maxControl = 1000;

  @override
  void dispose() {
    _owner.dispose();
    _control.dispose();
    super.dispose();
  }

  Future<void> _run(Future<void> Function() work) async {
    setState(() {
      _busy = true;
      _error = null;
    });
    try {
      await work();
      if (mounted) Navigator.of(context).pop(true);
    } catch (e) {
      if (mounted) {
        setState(() {
          _busy = false;
          _error = 'That could not be saved: $e';
        });
      }
    }
  }

  void _save() {
    final owner = _owner.text.trim();
    if (owner.isEmpty) {
      setState(() => _ownerError = 'Name who is accountable.');
      return;
    }
    setState(() => _ownerError = null);
    final control = _control.text.trim();
    _run(() => widget.onSave((owner: owner, targetDate: _target, interimControl: control.isEmpty ? null : control)));
  }

  Future<void> _pickDate() async {
    final now = DateTime.now();
    final picked = await showDatePicker(
      context: context,
      initialDate: _target ?? now,
      firstDate: DateTime(now.year - 1),
      lastDate: DateTime(now.year + 5),
    );
    if (picked != null) setState(() => _target = DateTime.utc(picked.year, picked.month, picked.day));
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
        title: Text(widget.row.cveId),
        content: SizedBox(
          width: 480,
          child: SingleChildScrollView(
            child: Column(mainAxisSize: MainAxisSize.min, crossAxisAlignment: CrossAxisAlignment.start, children: [
              TextField(
                key: const Key('treatment-owner'),
                controller: _owner,
                maxLength: _maxOwner,
                decoration: InputDecoration(labelText: 'Accountable owner (a name or a role)', errorText: _ownerError),
              ),
              Row(children: [
                Expanded(child: Text(_target == null ? 'No target date' : 'Fix by ${DateFormat('d MMM yyyy').format(_target!)}', key: const Key('treatment-target'))),
                TextButton(key: const Key('treatment-pick'), onPressed: _busy ? null : _pickDate, child: const Text('Pick a date')),
                if (_target != null) TextButton(onPressed: _busy ? null : () => setState(() => _target = null), child: const Text('No date')),
              ]),
              TextField(
                key: const Key('treatment-control'),
                controller: _control,
                maxLength: _maxControl,
                minLines: 2,
                maxLines: 4,
                decoration: const InputDecoration(labelText: 'What protects devices until it is fixed (optional)'),
              ),
              if (_error != null) Text(_error!, key: const Key('treatment-error'), style: TextStyle(color: Theme.of(context).colorScheme.error)),
            ]),
          ),
        ),
        actions: [
          if (widget.row.owner != null)
            TextButton(key: const Key('treatment-clear'), onPressed: _busy ? null : () => _run(widget.onClear), child: const Text('Remove')),
          TextButton(onPressed: _busy ? null : () => Navigator.of(context).pop(false), child: const Text('Cancel')),
          FilledButton(key: const Key('treatment-save'), onPressed: _busy ? null : _save, child: const Text('Save')),
        ],
      );
}
