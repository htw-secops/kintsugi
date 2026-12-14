import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/bitlocker_key.dart';
import '../../domain/usecases/bitlocker_key_usecases.dart';
import 'bitlocker_reveal_dialog.dart';

/// The host page's BitLocker recovery keys (IP-1158): each key this PC escrowed, current or superseded, who last revealed
/// it, and a Reveal button. No password is ever loaded here; Reveal opens [showBitLockerRevealDialog].
///
/// Loads itself, like `HostPrintersPanel`, and shows only when [GetHostBitLockerKeys] is registered, so a test that pumps
/// the host page alone gets no panel rather than a locator error.
class HostBitLockerKeysPanel extends StatefulWidget {
  const HostBitLockerKeysPanel({super.key, required this.hostId, required this.notEscrowed});

  final String hostId;

  /// The host's "Key not escrowed" signal (`HostSummary.recoveryKeyEscrow`), said above an empty list.
  final bool notEscrowed;

  static bool get available => locator.isRegistered<GetHostBitLockerKeys>();

  @override
  State<HostBitLockerKeysPanel> createState() => _HostBitLockerKeysPanelState();
}

class _HostBitLockerKeysPanelState extends State<HostBitLockerKeysPanel> {
  List<BitLockerKey>? _keys;
  String? _error;

  @override
  void initState() {
    super.initState();
    _load();
  }

  @override
  void didUpdateWidget(HostBitLockerKeysPanel oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.hostId != widget.hostId) {
      _keys = null;
      _error = null;
      _load();
    }
  }

  Future<void> _load() async {
    final hostId = widget.hostId;
    bool current() => mounted && hostId == widget.hostId;
    try {
      final keys = await locator<GetHostBitLockerKeys>()(hostId);
      if (current()) setState(() => _keys = keys);
    } on ApiException catch (error) {
      if (current()) setState(() => _error = error.message);
    } catch (_) {
      if (current()) setState(() => _error = "The server's answer could not be read.");
    }
  }

  Future<void> _reveal(BitLockerKey key) async {
    if (await showBitLockerRevealDialog(context, key)) await _load();
  }

  @override
  Widget build(BuildContext context) => KintsugiPanel(
        child: Padding(
          padding: const EdgeInsets.all(16),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              Text('BITLOCKER RECOVERY KEYS', style: Theme.of(context).textTheme.titleMedium),
              const SizedBox(height: 8),
              if (widget.notEscrowed) ...[
                const AlertBox.error(
                  'Key not escrowed: BitLocker is on, but Kintsugi holds no current recovery key for this PC. It is sent '
                  'at the next check-in by an agent that escrows keys.',
                ),
                const SizedBox(height: 8),
              ],
              if (_error case final error?)
                AlertBox.error(error)
              else if (_keys == null)
                const HintText('Loading...')
              else if (_keys!.isEmpty)
                const HintText('No recovery key has been escrowed for this PC.')
              else
                bitLockerKeysTable(context, _keys!, showHost: false, onReveal: _reveal),
            ],
          ),
        ),
      );
}
