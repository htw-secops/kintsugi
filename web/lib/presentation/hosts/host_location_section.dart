import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/router/app_router.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/location.dart';
import '../../domain/usecases/location_usecases.dart';
import 'hosts_format.dart';

enum _SwitchChoice {
  fleet('Fleet setting'),
  on('On'),
  off('Off');

  const _SwitchChoice(this.label);

  final String label;

  static _SwitchChoice of(bool? override) => switch (override) {
        null => fleet,
        true => on,
        false => off,
      };

  bool? get value => switch (this) {
        fleet => null,
        on => true,
        off => false,
      };
}

/// The host details panel's Location section (IP-1218): what is in force for this host, the override controls, the last
/// reading and how the agent's last attempt went. Loads when the panel opens. Shows nothing when the app has no such source
/// wired in (a test pumping the panel alone).
class HostLocationSection extends StatefulWidget {
  const HostLocationSection({super.key, required this.hostId});

  final String hostId;

  @override
  State<HostLocationSection> createState() => _HostLocationSectionState();
}

class _HostLocationSectionState extends State<HostLocationSection> {
  final _interval = TextEditingController();
  HostLocationSummary? _summary;
  String? _error;
  bool _loading = true;
  bool _saving = false;
  _SwitchChoice _choice = _SwitchChoice.fleet;
  bool _customInterval = false;

  bool get _available => locator.isRegistered<GetHostLocationSummary>();

  @override
  void initState() {
    super.initState();
    if (_available) _load();
  }

  @override
  void dispose() {
    _interval.dispose();
    super.dispose();
  }

  void _adopt(HostLocationSummary summary) {
    _summary = summary;
    _choice = _SwitchChoice.of(summary.enabledOverride);
    _customInterval = summary.intervalMinutesOverride != null;
    _interval.text = (summary.intervalMinutesOverride ?? summary.effective.intervalMinutes).toString();
  }

  Future<void> _load() async {
    try {
      final summary = await locator<GetHostLocationSummary>()(widget.hostId);
      if (!mounted) return;
      setState(() {
        _adopt(summary);
        _loading = false;
        _error = null;
      });
    } on ApiException catch (error) {
      if (!mounted) return;
      setState(() {
        _loading = false;
        _error = error.message;
      });
    }
  }

  Future<void> _save() async {
    setState(() {
      _saving = true;
      _error = null;
    });
    try {
      final summary = await locator<SetHostLocationOverride>()(
        widget.hostId,
        enabled: _choice.value,
        // The limits (5 to 1440) are the server's: a bad number comes back as a message under the control.
        intervalMinutes: _customInterval ? int.tryParse(_interval.text.trim()) : null,
      );
      if (!mounted) return;
      setState(() {
        _adopt(summary);
        _saving = false;
      });
    } on ApiException catch (error) {
      if (!mounted) return;
      setState(() {
        _saving = false;
        _error = error.message;
      });
    }
  }

  @override
  Widget build(BuildContext context) {
    if (!_available) return const SizedBox.shrink();
    final summary = _summary;
    if (summary == null) {
      return HintText(_loading ? 'Loading…' : (_error ?? 'Could not load the location settings.'));
    }

    final palette = context.palette;
    final effective = summary.effective;
    final reading = summary.lastReading;
    final statusText = summary.status == null
        ? 'No report yet'
        : (summary.statusDetail == null || summary.statusDetail!.isEmpty
            ? summary.status!.label
            : '${summary.status!.label}: ${summary.statusDetail}');

    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Text(
          effective.enabled ? 'Collecting every ${effective.intervalMinutes} minutes.' : 'Not collecting.',
          style: TextStyle(color: effective.enabled ? palette.text : palette.muted),
        ),
        const SizedBox(height: 8),
        LabelledField(
          label: 'Collect location',
          child: KintsugiDropdown<_SwitchChoice>(
            value: _choice,
            items: _SwitchChoice.values,
            labelOf: (value) => value.label,
            onChanged: _saving ? null : (value) => setState(() => _choice = value),
          ),
        ),
        const SizedBox(height: 8),
        LabelledField(
          label: 'Interval',
          child: Row(
            children: [
              Expanded(
                child: KintsugiDropdown<bool>(
                  value: _customInterval,
                  items: const [false, true],
                  labelOf: (custom) => custom ? 'Custom (minutes)' : 'Fleet setting',
                  onChanged: _saving ? null : (value) => setState(() => _customInterval = value),
                ),
              ),
              if (_customInterval) ...[
                const SizedBox(width: 8),
                SizedBox(
                  width: 96,
                  child: KintsugiTextField(controller: _interval, keyboardType: TextInputType.number, enabled: !_saving),
                ),
              ],
            ],
          ),
        ),
        const SizedBox(height: 8),
        Align(
          alignment: Alignment.centerLeft,
          child: SecondaryButton(label: 'Save location override', busy: _saving, onPressed: _save),
        ),
        if (_error != null) Padding(padding: const EdgeInsets.only(top: 6), child: Text(_error!, style: TextStyle(color: palette.red))),
        const SizedBox(height: 10),
        Text(
          reading == null
              ? 'No reading yet.'
              : 'Last reading ${DateFormat('d MMM yyyy, HH:mm').format(reading.capturedUtc.toLocal())} '
                  '(${hostRelativeAgo(reading.capturedUtc)}), within ${reading.accuracyMetres.round()} m.',
        ),
        const SizedBox(height: 4),
        HintText('Status: $statusText'),
        if (reading != null)
          Align(
            alignment: Alignment.centerLeft,
            child: Padding(
              padding: const EdgeInsets.only(top: 6),
              child: SecondaryButton(label: 'Show on map', onPressed: () => context.go(Routes.locationsFor(widget.hostId))),
            ),
          ),
      ],
    );
  }
}
