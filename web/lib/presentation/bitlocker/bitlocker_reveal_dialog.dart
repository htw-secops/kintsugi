import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/bitlocker_key.dart';
import '../../domain/usecases/bitlocker_key_usecases.dart';
import 'bitlocker_cubits.dart';

/// Asks why, reveals [key]'s recovery password once, and shows it to select or copy (IP-1158). The cubit holding the
/// password is created here and closed with the dialog, so nothing outlives it. Answers true when a password was
/// revealed, so the caller can reload the row's "last revealed".
Future<bool> showBitLockerRevealDialog(BuildContext context, BitLockerKey key) async =>
    await showDialog<bool>(
      context: context,
      builder: (_) => BlocProvider(
        create: (_) => BitLockerRevealCubit(locator<RevealBitLockerKey>(), key.id),
        child: _RevealDialog(bitLockerKey: key),
      ),
    ) ??
    false;

class _RevealDialog extends StatefulWidget {
  const _RevealDialog({required this.bitLockerKey});

  final BitLockerKey bitLockerKey;

  @override
  State<_RevealDialog> createState() => _RevealDialogState();
}

class _RevealDialogState extends State<_RevealDialog> {
  final _reason = TextEditingController();
  String? _copied;

  @override
  void initState() {
    super.initState();
    _reason.addListener(() => setState(() {}));
  }

  @override
  void dispose() {
    _reason.dispose();
    super.dispose();
  }

  Future<void> _copy(String password) async {
    try {
      await Clipboard.setData(ClipboardData(text: password));
      if (mounted) setState(() => _copied = 'Copied.');
    } catch (_) {
      if (mounted) setState(() => _copied = 'Copy failed: select the digits and copy them instead.');
    }
  }

  @override
  Widget build(BuildContext context) {
    final key = widget.bitLockerKey;
    final palette = context.palette;
    return BlocBuilder<BitLockerRevealCubit, BitLockerRevealState>(
      builder: (context, state) {
        final revealed = state.revealed;
        return AlertDialog(
          backgroundColor: palette.surface,
          shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(6), side: BorderSide(color: palette.border)),
          title: Text('BitLocker recovery key', style: Theme.of(context).textTheme.titleLarge),
          content: SizedBox(
            width: 560,
            child: Column(
              mainAxisSize: MainAxisSize.min,
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text('${key.hostname} (${key.serialNumber}), ${key.mountPoint}'),
                const SizedBox(height: 4),
                Text('Key ID ${key.protectorId}', style: AppTheme.mono(color: palette.text, size: 13)),
                const SizedBox(height: 16),
                if (revealed == null) ...[
                  KintsugiTextField(
                    key: const Key('bitlocker-reason'),
                    controller: _reason,
                    hintText: 'Why is the key needed? For example, the ticket or the call.',
                    maxLines: 3,
                    minLines: 2,
                  ),
                  const SizedBox(height: 8),
                  const HintText(
                    'The reveal is recorded with your name and this reason, on the host\'s activity timeline and in '
                    'the BitLocker reveal record, which is kept even after the host is removed.',
                  ),
                  const SizedBox(height: 4),
                  const HintText(
                    'A revealed key is a used key: once the PC checks in again, it gets a new recovery key, and this one '
                    'stops working. Unlock the PC with it before then.',
                  ),
                ] else ...[
                  _PasswordBox(password: revealed.recoveryPassword),
                  const SizedBox(height: 4),
                  const HintText(
                    'If you copy it, clear your clipboard once you have used it.',
                    key: Key('bitlocker-clipboard-note'),
                  ),
                  const SizedBox(height: 8),
                  Row(
                    children: [
                      SecondaryButton(
                        key: const Key('bitlocker-copy'),
                        label: 'Copy',
                        onPressed: () => _copy(revealed.recoveryPassword),
                      ),
                      if (_copied case final note?) ...[const SizedBox(width: 12), Flexible(child: HintText(note))],
                    ],
                  ),
                  const SizedBox(height: 8),
                  const HintText('Recorded with your name. The key is not kept in this page once you close this dialog.'),
                ],
                if (state.error case final error?) ...[const SizedBox(height: 12), AlertBox.error(error)],
              ],
            ),
          ),
          actions: [
            SecondaryButton(
              key: const Key('bitlocker-close'),
              label: 'Close',
              onPressed: () => Navigator.of(context).pop(revealed != null),
            ),
            if (revealed == null)
              PrimaryButton(
                key: const Key('bitlocker-reveal'),
                label: 'Reveal',
                busy: state.busy,
                onPressed: BitLockerRevealCubit.reasonIsEnough(_reason.text)
                    ? () => context.read<BitLockerRevealCubit>().reveal(_reason.text)
                    : null,
              ),
          ],
        );
      },
    );
  }
}

/// The 48 digits, large and monospaced, in the groups `manage-bde` and the recovery screen use. Selectable like all text
/// in this app (the app-wide `SelectionArea`).
class _PasswordBox extends StatelessWidget {
  const _PasswordBox({required this.password});

  final String password;

  @override
  Widget build(BuildContext context) => Container(
        key: const Key('bitlocker-password'),
        width: double.infinity,
        padding: const EdgeInsets.all(12),
        decoration: BoxDecoration(
          color: context.palette.subtle,
          borderRadius: BorderRadius.circular(6),
          border: Border.all(color: context.palette.border),
        ),
        child: Text(password, style: AppTheme.mono(color: context.palette.text, size: 18)),
      );
}

/// The keys table the host panel and the lookup share. [showHost] adds the host column, for the lookup.
Widget bitLockerKeysTable(
  BuildContext context,
  List<BitLockerKey> keys, {
  required bool showHost,
  required void Function(BitLockerKey) onReveal,
}) {
  final chipWidth = [
    StatusChip.widthFor(context, 'Current'),
    StatusChip.widthFor(context, 'Superseded'),
    StatusChip.widthFor(context, 'Rotation pending'),
  ].reduce((a, b) => a > b ? a : b);
  return KintsugiTable(
    minWidth: showHost ? 980 : 820,
    columns: [
      const TableColumnSpec(label: 'Key ID', width: FlexColumnWidth(1.4)),
      if (showHost) const TableColumnSpec(label: 'Host', width: FlexColumnWidth(1.4)),
      const TableColumnSpec(label: 'Volume', width: FixedColumnWidth(80)),
      const TableColumnSpec(label: 'Escrowed', width: FixedColumnWidth(140)),
      TableColumnSpec(label: 'State', width: TableColumnSpec.forContent(chipWidth)),
      const TableColumnSpec(label: 'Last revealed', width: FlexColumnWidth(1.3)),
      const TableColumnSpec(label: 'Actions', width: FixedColumnWidth(110)),
    ],
    rows: [
      for (final key in keys)
        KintsugiTableRow(
          key: ValueKey('bitlocker-key-${key.id}'),
          cells: [
            Tooltip(message: key.protectorId, child: Text(key.shortId, style: AppTheme.mono(color: context.palette.text, size: 13))),
            if (showHost)
              Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text(key.hostname),
                  HintText(key.hostRemoved ? '${key.serialNumber} · removed' : key.serialNumber),
                ],
              ),
            Text(key.mountPoint),
            LocalTimestamp(key.firstEscrowedUtc),
            !key.current
                ? const StatusChip('Superseded', statusKey: 'unknown')
                : key.rotationPending
                    ? const Tooltip(
                        message: 'This key was revealed. The PC replaces it with a new one, escrowed first, at its next check-in.',
                        child: StatusChip('Rotation pending', statusKey: 'update-available'),
                      )
                    : const StatusChip('Current', statusKey: 'up-to-date'),
            key.lastRevealedUtc == null
                ? const NoValue()
                : Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [LocalTimestamp(key.lastRevealedUtc), if (key.lastRevealedBy case final by?) HintText(by)],
                  ),
            SecondaryButton(key: Key('bitlocker-reveal-${key.id}'), label: 'Reveal', onPressed: () => onReveal(key)),
          ],
        ),
    ],
  );
}
