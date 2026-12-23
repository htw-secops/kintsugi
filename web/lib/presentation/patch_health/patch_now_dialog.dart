import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/application.dart';
import '../../domain/usecases/application_usecases.dart';
import 'patch_health_model.dart';

/// Confirms and sends "patch these hosts now". Completes with the server's answer, or null when the
/// administrator cancelled or it failed (the dialog says why before it closes).
///
/// The wording is deliberate. The instruction goes to every host named, and each host decides on its
/// own what to do about the person at it, so this dialog cannot say which hosts will show a warning
/// and says what the rule is instead.
Future<ForcedPatchRunResult?> showPatchNowDialog(BuildContext context, List<HealthItem> items) =>
    showDialog<ForcedPatchRunResult>(
      context: context,
      builder: (_) => _PatchNowDialog(items: items),
    );

class _PatchNowDialog extends StatefulWidget {
  const _PatchNowDialog({required this.items});

  final List<HealthItem> items;

  @override
  State<_PatchNowDialog> createState() => _PatchNowDialogState();
}

class _PatchNowDialogState extends State<_PatchNowDialog> {
  bool _sending = false;
  String? _error;

  // One instruction per operating system, because the name it travels under is the system's own. Built on the first
  // send and shrunk as each system is queued, so a second press after a partial failure sends only what is missing.
  Map<String, List<String>>? _remaining;
  final _queued = <String, int>{};
  final _notRequested = <String>[];

  ForcedPatchRunResult get _sofar =>
      ForcedPatchRunResult(requested: _queued.values.fold(0, (a, b) => a + b), notRequested: List.of(_notRequested));

  Future<void> _send() async {
    setState(() {
      _sending = true;
      _error = null;
    });
    final remaining = _remaining ??= {
      for (final item in widget.items) ?patchNowNameFor(item.operatingSystem): <String>[],
    };
    for (final item in widget.items) {
      final name = patchNowNameFor(item.operatingSystem);
      if (name != null && !_queued.containsKey(name) && !remaining[name]!.contains(item.hostname)) {
        remaining[name]!.add(item.hostname);
      }
    }
    final failed = <String, String>{};
    for (final entry in remaining.entries.toList()) {
      try {
        final result = await locator<RequestForcedPatchRuns>()(
          applicationName: entry.key,
          platform: entry.key,
          hostNames: entry.value,
        );
        _queued[entry.key] = result.requested;
        _notRequested.addAll(result.notRequested);
        remaining.remove(entry.key);
      } on ApiException catch (error) {
        failed[entry.key] = error.message;
      }
    }
    if (!mounted) return;
    if (failed.isEmpty) {
      Navigator.of(context).pop(_sofar);
      return;
    }
    setState(() {
      _sending = false;
      _error = _queued.isEmpty
          ? failed.values.first
          : 'Queued for ${_queued.keys.join(' and ')} hosts (${_sofar.requested}). '
              'Not queued for ${failed.keys.join(' and ')} hosts: ${failed.values.first} '
              'Patch now again sends only what is missing; Close keeps what was queued.';
    });
  }

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final count = widget.items.length;
    final anyOffline = widget.items.any((i) => i.kind == HealthKind.offline);
    final anyWindows = widget.items.any((i) => patchNowNameFor(i.operatingSystem) == windowsPatchNowName);
    final anyLinux = widget.items.any((i) => patchNowNameFor(i.operatingSystem) == linuxPatchNowName);

    return AlertDialog(
      backgroundColor: palette.surface,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(6),
        side: BorderSide(color: palette.border),
      ),
      title: Text(
        count == 1 ? 'Patch ${widget.items.single.hostname} now' : 'Patch $count hosts now',
        style: Theme.of(context).textTheme.titleLarge,
      ),
      content: SizedBox(
        width: 520,
        child: SingleChildScrollView(
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              if (anyWindows)
                const AlertBox.info(
                  'Each Windows host installs its pending Windows updates, and restarts only if Windows says it '
                  'needs to. If somebody is working at it, they first get a 5-minute "save your work" '
                  'warning that cannot be delayed; behind a locked screen the install starts right away. '
                  'A restart gets Windows\' own 5-minute countdown, and is skipped while anybody signed in '
                  'is locked or disconnected: the update then finishes at the next restart. A host nobody '
                  'is signed in to starts within a minute with no warning, and restarts a minute after '
                  'the install if Windows needs it. A feature upgrade waiting three days after a failed try '
                  'is tried again once the Windows updates are in, on mains power.',
                ),
              if (anyWindows && anyLinux) const SizedBox(height: 10),
              if (anyLinux)
                const AlertBox.info(
                  'Each Linux host installs every waiting package update, new kernels included. It never '
                  'restarts the device: a desktop only reports that a restart is needed. A snap that is open '
                  'is updated anyway, and the open app keeps its old version until it is closed. If somebody is '
                  'working at it they first get the 5-minute "save your work" warning.',
                ),
              if (anyOffline) ...[
                const SizedBox(height: 10),
                const HintText(
                  'A host that is offline keeps the request for 24 hours and starts when it next checks in.',
                ),
              ],
              const SizedBox(height: 12),
              for (final item in widget.items)
                Padding(
                  padding: const EdgeInsets.symmetric(vertical: 2),
                  child: Row(
                    children: [
                      Expanded(child: Text(item.hostname)),
                      HintText(item.kind == HealthKind.offline ? 'offline' : item.cause),
                    ],
                  ),
                ),
              const SizedBox(height: 10),
              const HintText(
                'Only the fixed operating-system update install runs. Nothing typed here is sent to the host.',
              ),
              if (_error != null) ...[
                const SizedBox(height: 10),
                AlertBox.error(_error!),
              ],
            ],
          ),
        ),
      ),
      actions: [
        SecondaryButton(
          label: _queued.isEmpty ? 'Cancel' : 'Close',
          // Closing after a partial send hands back what was queued, so the screen reports it and refreshes.
          onPressed: _sending ? null : () => Navigator.of(context).pop(_queued.isEmpty ? null : _sofar),
        ),
        PrimaryButton(
          label: count == 1 ? 'Patch now' : 'Patch $count hosts now',
          busy: _sending,
          onPressed: _send,
        ),
      ],
    );
  }
}
