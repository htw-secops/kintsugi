import 'dart:async';

import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/falcon_repair_route.dart';
import '../../domain/usecases/falcon_repair_route_usecases.dart';

/// The wording the confirm dialog carries. Pinned by a test, because it is the whole warning an administrator gets.
const falconRepairConfirmText = 'This PC will be without CrowdStrike until Windows has reinstalled, usually 2–4 hours. '
    'Kintsugi puts it back automatically.';

/// What the cancel dialog says. Pinned by a test.
const falconRepairCancelText = 'The route stops and cleans up in Falcon. If CrowdStrike has already been removed from this PC, Kintsugi puts it back.';

/// What the close dialog says. Pinned by a test: the whole warning is that CrowdStrike may still be missing.
const falconRepairCloseText = 'This route failed and is only waiting for CrowdStrike to come back on this PC. Closing it stops Kintsugi waiting, '
    'frees the route and lets the PC be removed. CrowdStrike may still be missing from that PC. Who closed it, and when, is recorded.';

/// How often a route that is still open is read again.
const falconRepairRefresh = Duration(seconds: 30);

/// The device page's CrowdStrike repair route (IP-1342): "Repair blocked by CrowdStrike" with the one button that starts a
/// route, then that route's step and last error. It reads its own status, and shows nothing for a PC that is not blocked and
/// has no route, so every other device page is as it was. **Only the button starts a route**: nothing here does it by itself.
class FalconRepairRoutePanel extends StatefulWidget {
  const FalconRepairRoutePanel({super.key, required this.hostId});

  final String hostId;

  @override
  State<FalconRepairRoutePanel> createState() => _FalconRepairRoutePanelState();
}

class _FalconRepairRoutePanelState extends State<FalconRepairRoutePanel> {
  FalconRepairStatus? _status;
  String? _error;
  bool _starting = false;
  Timer? _timer;

  @override
  void initState() {
    super.initState();
    _load();
  }

  @override
  void dispose() {
    _timer?.cancel();
    super.dispose();
  }

  Future<void> _load() async {
    try {
      final status = await locator<GetFalconRepairStatus>()(widget.hostId);
      if (!mounted) return;
      setState(() => _status = status);
    } on ApiException {
      // The panel is an extra: a failed read leaves the page as it was.
    }
    _timer?.cancel();
    if (mounted && (_status?.route?.open ?? false)) _timer = Timer(falconRepairRefresh, _load);
  }

  Future<void> _start() async {
    final confirmed = await showDialog<bool>(context: context, builder: (_) => const _ConfirmDialog());
    if (confirmed != true || !mounted) return;
    setState(() {
      _starting = true;
      _error = null;
    });
    try {
      await locator<StartFalconRepairRoute>()(widget.hostId);
      await _load();
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    } finally {
      if (mounted) setState(() => _starting = false);
    }
  }

  Future<void> _close() async {
    final confirmed = await showDialog<bool>(context: context, builder: (_) => const _CloseDialog());
    if (confirmed != true || !mounted) return;
    setState(() {
      _starting = true;
      _error = null;
    });
    try {
      await locator<CloseFalconRepairRoute>()(widget.hostId);
      await _load();
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    } finally {
      if (mounted) setState(() => _starting = false);
    }
  }

  Future<void> _cancel() async {
    final confirmed = await showDialog<bool>(context: context, builder: (_) => const _CancelDialog());
    if (confirmed != true || !mounted) return;
    setState(() {
      _starting = true;
      _error = null;
    });
    try {
      await locator<CancelFalconRepairRoute>()(widget.hostId);
      await _load();
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    } finally {
      if (mounted) setState(() => _starting = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final status = _status;
    if (status == null || !(status.blocked || status.route != null)) return const SizedBox.shrink();
    final route = status.route;
    final palette = context.palette;
    return Padding(
      padding: const EdgeInsets.only(bottom: 14),
      child: KintsugiPanel(
        child: Padding(
          padding: const EdgeInsets.all(14),
          child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
            Text(
              route != null && route.open ? 'CrowdStrike repair route' : 'Repair blocked by CrowdStrike',
              style: Theme.of(context).textTheme.titleMedium?.copyWith(fontWeight: FontWeight.w700),
            ),
            const SizedBox(height: 6),
            if (route == null || !route.open)
              const HintText(
                'Windows\' repair install rolled back on a CrowdStrike driver. Kintsugi can take CrowdStrike off this one PC, '
                'run the repair again and put CrowdStrike back. It only starts when you press the button, and only for this PC.',
              ),
            if (route != null) ...[
              if (route.open) const SizedBox(height: 4),
              Text(route.state.label, style: TextStyle(color: palette.text, fontWeight: FontWeight.w600)),
              HintText('Started by ${route.requestedBy}.'),
              if (route.lastError != null) ...[
                const SizedBox(height: 8),
                AlertBox.error(route.lastError!),
              ],
            ],
            if (_error != null) ...[const SizedBox(height: 8), AlertBox.error(_error!)],
            // Any open route that has not already stopped can be cancelled; one that has is finishing by itself.
            if (route != null && route.open && route.state != FalconRepairRouteState.failed) ...[
              const SizedBox(height: 10),
              SecondaryButton(label: 'Cancel route', busy: _starting, onPressed: _cancel),
            ],
            if (route != null && route.canClose) ...[
              const SizedBox(height: 10),
              SecondaryButton(label: 'Close route', busy: _starting, onPressed: _close),
            ],
            if (route != null && route.closedBy != null) HintText('Closed by ${route.closedBy}. CrowdStrike may still be missing from this PC.'),
            if (status.canStart) ...[
              const SizedBox(height: 10),
              PrimaryButton(label: 'Remove CrowdStrike for the repair', busy: _starting, onPressed: _start),
            ] else if (status.whyNot != null) ...[
              const SizedBox(height: 8),
              HintText(status.whyNot!),
            ],
          ]),
        ),
      ),
    );
  }
}

class _ConfirmDialog extends StatelessWidget {
  const _ConfirmDialog();

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    return AlertDialog(
      backgroundColor: palette.surface,
      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(6), side: BorderSide(color: palette.border)),
      title: Text('Remove CrowdStrike for the repair?', style: Theme.of(context).textTheme.titleLarge),
      content: const SizedBox(width: 460, child: Text(falconRepairConfirmText)),
      actions: [
        SecondaryButton(label: 'Cancel', onPressed: () => Navigator.of(context).pop(false)),
        PrimaryButton(label: 'Remove CrowdStrike', onPressed: () => Navigator.of(context).pop(true)),
      ],
    );
  }
}

class _CloseDialog extends StatelessWidget {
  const _CloseDialog();

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    return AlertDialog(
      backgroundColor: palette.surface,
      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(6), side: BorderSide(color: palette.border)),
      title: Text('Close this failed route?', style: Theme.of(context).textTheme.titleLarge),
      content: const SizedBox(width: 460, child: Text(falconRepairCloseText)),
      actions: [
        SecondaryButton(label: 'Keep it open', onPressed: () => Navigator.of(context).pop(false)),
        PrimaryButton(label: 'Close route', onPressed: () => Navigator.of(context).pop(true)),
      ],
    );
  }
}

class _CancelDialog extends StatelessWidget {
  const _CancelDialog();

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    return AlertDialog(
      backgroundColor: palette.surface,
      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(6), side: BorderSide(color: palette.border)),
      title: Text('Cancel the CrowdStrike repair route?', style: Theme.of(context).textTheme.titleLarge),
      content: const SizedBox(width: 460, child: Text(falconRepairCancelText)),
      actions: [
        SecondaryButton(label: 'Keep going', onPressed: () => Navigator.of(context).pop(false)),
        PrimaryButton(label: 'Cancel route', onPressed: () => Navigator.of(context).pop(true)),
      ],
    );
  }
}

/// The Falcon settings screen's note about the two extra scopes a repair route needs, and, in words, the last time Falcon said one
/// was missing. Reads its own answer and shows the scopes either way, because the API client is granted them in the Falcon console.
class FalconRepairScopeNote extends StatefulWidget {
  const FalconRepairScopeNote({super.key});

  @override
  State<FalconRepairScopeNote> createState() => _FalconRepairScopeNoteState();
}

class _FalconRepairScopeNoteState extends State<FalconRepairScopeNote> {
  FalconRepairScopes? _scopes;

  @override
  void initState() {
    super.initState();
    unawaited(_load());
  }

  Future<void> _load() async {
    try {
      final scopes = await locator<GetFalconRepairScopes>()();
      if (mounted) setState(() => _scopes = scopes);
    } on ApiException {
      // Left out: the screen works without it.
    }
  }

  @override
  Widget build(BuildContext context) {
    final scopes = _scopes;
    if (scopes == null) return const SizedBox.shrink();
    return Padding(
      padding: const EdgeInsets.only(top: 12),
      child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
        HintText('To remove CrowdStrike from a PC for a repair install (the button on a blocked PC\'s device page), the same API client also needs '
            '${scopes.required.map((s) => '"$s"').join(' and ')}. Grant them in the Falcon console; nothing is changed in Falcon without them.'),
        if (scopes.lastScopeProblem != null) ...[const SizedBox(height: 8), AlertBox.error(scopes.lastScopeProblem!)],
      ]),
    );
  }
}
