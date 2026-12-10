import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/platform/time_zone.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/host.dart';
import '../../domain/usecases/host_usecases.dart';
import 'hosts_format.dart';

/// "Last patched 3 days ago", from the server's report of its last server patch run, or "Never patched by Kintsugi".
String serverLastPatchedText(HostSummary host, {DateTime? now}) => switch (hostRelativeAgo(host.lastServerRunFinishedUtc, now: now)) {
      final ago? => 'Last patched $ago',
      null => 'Never patched by Kintsugi',
    };

/// The Servers view's Mode cell (IP-1130): the mode, Last patched beneath it, and "Do now requested" while one waits.
/// One column rather than two, so the Servers table stays inside the End-user devices table's width (web/CLAUDE.md).
class ServerPatchModeCell extends StatelessWidget {
  const ServerPatchModeCell({super.key, required this.host});

  final HostSummary host;

  @override
  Widget build(BuildContext context) => Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Text(host.patchMode.label, maxLines: 1, overflow: TextOverflow.ellipsis),
          if (host.patchMode == ServerPatchMode.window && host.patchWindow != null)
            Padding(
              padding: const EdgeInsets.only(top: 2),
              child: HintText('${host.patchWindow!.dayName.substring(0, 3)} ${host.patchWindow!.start}, '
                  '${host.patchWindow!.hours} h'),
            ),
          Padding(padding: const EdgeInsets.only(top: 2), child: HintText(serverLastPatchedText(host))),
          if (host.patchRunPending)
            const Padding(
              padding: EdgeInsets.only(top: 4),
              child: StatusChip('Do now requested', statusKey: 'update-available'),
            ),
        ],
      );
}

/// The details panel's patching controls for a server (IP-1130): the mode picker, the window editor in Window mode, and
/// Do now in Window and Manual mode.
///
/// **The Kintsugi server decides when the server patches**, at each hourly check-in, so nothing here talks to the agent.
/// The window is saved with this browser's IANA time zone ([TimeZoneSource]); the server keeps the start as wall-clock time
/// in it, so daylight saving does not move it. Like maintenance mode, once a button here has been pressed the panel goes
/// by what it set rather than by the [HostSummary] it opened with, which is stale until the list's next poll.
class ServerPatchingControls extends StatefulWidget {
  const ServerPatchingControls({super.key, required this.host});

  final HostSummary host;

  @override
  State<ServerPatchingControls> createState() => _ServerPatchingControlsState();
}

class _ServerPatchingControlsState extends State<ServerPatchingControls> {
  /// What the server has, as far as this panel knows.
  late ServerPatchMode _savedMode = widget.host.patchMode;
  late ServerPatchWindow? _savedWindow = widget.host.patchWindow;
  late bool _pending = widget.host.patchRunPending;

  /// What the picker and the window editor show.
  late ServerPatchMode _mode = _savedMode;
  late int _day = _savedWindow?.day ?? DateTime.sunday;
  late String _start = _savedWindow?.start ?? '22:00';
  late int _hours = _savedWindow?.hours ?? 2;

  bool _saving = false;
  bool _requesting = false;
  String? _error;

  /// Every half hour of the day, which is what the window's start can be. A saved start off the half hour (set through the
  /// API) is offered too, so the picker can show it.
  List<String> get _starts => {
        for (var minutes = 0; minutes < 24 * 60; minutes += 30)
          '${(minutes ~/ 60).toString().padLeft(2, '0')}:${(minutes % 60).toString().padLeft(2, '0')}',
        _start,
      }.toList()
        ..sort();

  String? get _zone => _mode == ServerPatchMode.window ? locator<TimeZoneSource>().ianaName : null;

  ServerPatchWindow _draftWindow(String zone) =>
      ServerPatchWindow(day: _day, start: _start, hours: _hours, timeZone: zone);

  bool get _changed {
    if (_mode != _savedMode) return true;
    if (_mode != ServerPatchMode.window) return false;
    final saved = _savedWindow;
    return saved == null || saved.day != _day || saved.start != _start || saved.hours != _hours;
  }

  Future<void> _save() async {
    ServerPatchWindow? window;
    if (_mode == ServerPatchMode.window) {
      final zone = _zone;
      if (zone == null) {
        setState(() => _error = "This browser didn't say which time zone it is in, so the window can't be saved.");
        return;
      }
      window = _draftWindow(zone);
    }

    setState(() {
      _saving = true;
      _error = null;
    });
    try {
      await locator<ServerPatching>().setMode(widget.host.id, _mode, window: window);
      if (!mounted) return;
      setState(() {
        _savedMode = _mode;
        if (window != null) _savedWindow = window;
      });
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = 'Could not change the patch mode: ${error.message}');
    } finally {
      if (mounted) setState(() => _saving = false);
    }
  }

  Future<void> _doNow() async {
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (dialogContext) => AlertDialog(
        backgroundColor: dialogContext.palette.surface,
        shape: RoundedRectangleBorder(
          borderRadius: BorderRadius.circular(6),
          side: BorderSide(color: dialogContext.palette.border),
        ),
        title: Text('Patch ${widget.host.hostname} now?', style: Theme.of(dialogContext).textTheme.titleLarge),
        content: const HintText(
          'The server installs its pending operating-system and application updates at its next check-in, within the '
          'hour, and restarts if an update needs it. The request is recorded on its activity timeline with your name.',
        ),
        actions: [
          SecondaryButton(
            key: const Key('patch-do-now-cancel'),
            label: 'Cancel',
            onPressed: () => Navigator.of(dialogContext).pop(false),
          ),
          PrimaryButton(
            key: const Key('patch-do-now-confirm'),
            label: 'Do now',
            onPressed: () => Navigator.of(dialogContext).pop(true),
          ),
        ],
      ),
    );
    if (confirmed != true || !mounted) return;

    setState(() {
      _requesting = true;
      _error = null;
    });
    try {
      await locator<ServerPatching>().doNow(widget.host.id);
      if (mounted) setState(() => _pending = true);
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = 'Could not request Do now: ${error.message}');
    } finally {
      if (mounted) setState(() => _requesting = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final host = widget.host;
    final savedWindow = _savedWindow;
    final zone = _mode == ServerPatchMode.window ? _zone : null;

    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        HintText(switch (_savedMode) {
          ServerPatchMode.anytime =>
            'Patches whenever something is pending, at any check-in, and restarts if an update needs it.',
          ServerPatchMode.window => savedWindow == null
              ? 'Patches only inside its weekly window, or when you press Do now.'
              : 'Patches only inside its weekly window, ${savedWindow.label}, or when you press Do now.',
          ServerPatchMode.manual => 'Patches nothing until you press Do now.',
        }),
        if (host.inMaintenance) ...[
          const SizedBox(height: 6),
          const HintText('Maintenance mode is on, and it holds every patch mode and Do now until it ends.'),
        ],
        const SizedBox(height: 10),
        KintsugiDropdown<ServerPatchMode>(
          key: const Key('patch-mode-picker'),
          value: _mode,
          items: ServerPatchMode.values,
          labelOf: (mode) => mode.label,
          onChanged: _saving ? null : (mode) => setState(() => _mode = mode),
        ),
        if (_mode == ServerPatchMode.window) ...[
          const SizedBox(height: 8),
          Row(
            children: [
              Expanded(
                flex: 3,
                child: KintsugiDropdown<int>(
                  key: const Key('patch-window-day'),
                  value: _day,
                  items: const [1, 2, 3, 4, 5, 6, 7],
                  labelOf: (day) => ServerPatchWindow.dayNames[day - 1],
                  onChanged: _saving ? null : (day) => setState(() => _day = day),
                ),
              ),
              const SizedBox(width: 8),
              Expanded(
                flex: 2,
                child: KintsugiDropdown<String>(
                  key: const Key('patch-window-start'),
                  value: _start,
                  items: _starts,
                  onChanged: _saving ? null : (start) => setState(() => _start = start),
                ),
              ),
              const SizedBox(width: 8),
              Expanded(
                flex: 2,
                child: KintsugiDropdown<int>(
                  key: const Key('patch-window-hours'),
                  value: _hours,
                  items: [for (var h = ServerPatchWindow.minHours; h <= ServerPatchWindow.maxHours; h++) h],
                  labelOf: (hours) => hours == 1 ? '1 hour' : '$hours hours',
                  onChanged: _saving ? null : (hours) => setState(() => _hours = hours),
                ),
              ),
            ],
          ),
          const SizedBox(height: 6),
          HintText(zone == null
              ? "This browser didn't say which time zone it is in, so the window can't be saved here."
              : 'In $zone, this browser\'s time zone. Daylight saving does not move it.'),
        ],
        const SizedBox(height: 8),
        Row(
          children: [
            SecondaryButton(
              key: const Key('patch-mode-save'),
              label: _saving ? 'Saving…' : 'Save mode',
              onPressed: _saving || !_changed ? null : _save,
            ),
            if (_savedMode.takesDoNow) ...[
              const SizedBox(width: 8),
              SecondaryButton(
                key: const Key('patch-do-now'),
                label: _requesting ? 'Requesting…' : 'Do now',
                tooltip: 'Patches at its next check-in, within the hour, and restarts if it needs to',
                onPressed: _requesting || _pending || host.inMaintenance ? null : _doNow,
              ),
            ],
          ],
        ),
        if (_pending && _savedMode.takesDoNow) ...[
          const SizedBox(height: 8),
          const Align(
            alignment: Alignment.centerLeft,
            child: StatusChip('Do now requested', key: Key('patch-do-now-pending'), statusKey: 'update-available'),
          ),
          const SizedBox(height: 4),
          const HintText('It patches at its next check-in, within the hour, and restarts if it needs to.'),
        ],
        const SizedBox(height: 8),
        HintText(serverLastPatchedText(host)),
        if (_error != null) ...[
          const SizedBox(height: 6),
          Text(_error!, style: TextStyle(color: context.palette.red)),
        ],
      ],
    );
  }
}
