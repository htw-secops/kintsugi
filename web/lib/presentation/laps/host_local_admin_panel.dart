import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/laps.dart';
import '../../domain/usecases/laps_usecases.dart';
import 'laps_reveal_dialog.dart';

/// The host page's local administrator card (IP-1272): the managed account, when its password was last rotated and when it
/// next will be, and Reveal and Rotate now. No password is ever loaded here; Reveal opens [showLocalAdminRevealDialog].
///
/// Loads itself, like `HostBitLockerKeysPanel`, and shows only when [GetHostLocalAdmin] is registered.
class HostLocalAdminPanel extends StatefulWidget {
  const HostLocalAdminPanel({super.key, required this.hostId});

  final String hostId;

  static bool get available => locator.isRegistered<GetHostLocalAdmin>();

  @override
  State<HostLocalAdminPanel> createState() => _HostLocalAdminPanelState();
}

class _HostLocalAdminPanelState extends State<HostLocalAdminPanel> {
  HostLocalAdmin? _card;
  bool _loaded = false;
  String? _error;
  String? _note;
  bool _busy = false;
  String? _generation;

  @override
  void initState() {
    super.initState();
    _load();
  }

  @override
  void didUpdateWidget(HostLocalAdminPanel oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.hostId != widget.hostId) {
      _card = null;
      _loaded = false;
      _error = null;
      _generation = null;
      _load();
    }
  }

  Future<void> _load() async {
    final hostId = widget.hostId;
    bool current() => mounted && hostId == widget.hostId;
    try {
      final card = await locator<GetHostLocalAdmin>()(hostId);
      if (current()) {
        setState(() {
          _card = card;
          _loaded = true;
          _error = null;
          final names = [for (final g in card?.generations ?? const <LocalAdminGeneration>[]) g.generation];
          if (!names.contains(_generation)) _generation = names.isEmpty ? null : names.first;
        });
      }
    } on ApiException catch (error) {
      if (current()) setState(() => _error = error.message);
    } catch (_) {
      if (current()) setState(() => _error = "The server's answer could not be read.");
    }
  }

  Future<void> _reveal(HostLocalAdmin card) async {
    final generation = card.generations.where((g) => g.generation == _generation).firstOrNull;
    if (generation == null) return;
    if (await showLocalAdminRevealDialog(context, card, generation)) await _load();
  }

  Future<void> _rotate(HostLocalAdmin card) async {
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        backgroundColor: context.palette.surface,
        title: const Text('Rotate now?'),
        content: Text('${card.hostname} sets a new password for ${card.account} at its next check-in. The current one stops working then.'),
        actions: [
          SecondaryButton(key: const Key('laps-rotate-cancel'), label: 'Cancel', onPressed: () => Navigator.of(context).pop(false)),
          PrimaryButton(key: const Key('laps-rotate-confirm'), label: 'Rotate now', onPressed: () => Navigator.of(context).pop(true)),
        ],
      ),
    );
    if (confirmed != true) return;
    setState(() {
      _busy = true;
      _note = null;
      _error = null;
    });
    try {
      await locator<RotateLocalAdminNow>()(card.hostId);
      _note = 'Rotation requested. The PC does it at its next check-in.';
      await _load();
    } on ApiException catch (error) {
      _error = error.message;
    } catch (_) {
      _error = "The server's answer could not be read.";
    }
    if (mounted) setState(() => _busy = false);
  }

  @override
  Widget build(BuildContext context) {
    final card = _card;
    return KintsugiPanel(
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Text('LOCAL ADMINISTRATOR', style: Theme.of(context).textTheme.titleMedium),
            const SizedBox(height: 8),
            if (_error case final error?) AlertBox.error(error),
            if (_note case final note?) AlertBox.success(note),
            if (!_loaded && _error == null)
              const HintText('Loading…')
            else if (card == null && _error == null)
              const HintText(
                'This PC has not reported a local administrator yet. It does once local admin rotation is switched on for it '
                'in Settings, and its agent is a build that rotates.',
              )
            else if (card != null) ...[
              Wrap(spacing: 8, runSpacing: 8, crossAxisAlignment: WrapCrossAlignment.center, children: [
                StatusChip(card.state, statusKey: card.state == 'ok' ? 'up-to-date' : 'update-available'),
                if (card.overdue) const StatusChip('Overdue', statusKey: 'patch-failed'),
                if (card.rotatePending) const StatusChip('Rotation pending', statusKey: 'update-available'),
              ]),
              const SizedBox(height: 8),
              _line('Account', card.account.isEmpty ? '—' : card.account),
              _lineWidget('Last rotated', LocalTimestamp(card.lastRotatedUtc)),
              _lineWidget('Next rotation', LocalTimestamp(card.nextRotationUtc)),
              if (card.lastError case final error?) _line('Last error', error),
              const SizedBox(height: 12),
              if (card.generations.isEmpty)
                const HintText('No password is stored for this PC yet.')
              else
                Row(children: [
                  SizedBox(
                    width: 280,
                    child: KintsugiDropdown<String>(
                      value: _generation ?? card.generations.first.generation,
                      items: [for (final g in card.generations) g.generation],
                      labelOf: (id) => card.generations.firstWhere((g) => g.generation == id).label,
                      onChanged: (next) => setState(() => _generation = next),
                    ),
                  ),
                  const SizedBox(width: 12),
                  SecondaryButton(key: const Key('laps-open-reveal'), label: 'Reveal', onPressed: _busy ? null : () => _reveal(card)),
                  const SizedBox(width: 8),
                  SecondaryButton(key: const Key('laps-rotate'), label: 'Rotate now', onPressed: _busy ? null : () => _rotate(card)),
                ]),
            ],
          ],
        ),
      ),
    );
  }

  Widget _line(String label, String value) => _lineWidget(label, Text(value));

  Widget _lineWidget(String label, Widget value) => Padding(
        padding: const EdgeInsets.symmetric(vertical: 2),
        child: Row(children: [SizedBox(width: 140, child: HintText(label)), value]),
      );
}
