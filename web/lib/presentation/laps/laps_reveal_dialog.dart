import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/laps.dart';
import '../../domain/usecases/laps_usecases.dart';
import 'laps_cubits.dart';

/// Asks why, reveals one generation of [host]'s local administrator password once, and shows it masked with Show and Copy
/// (IP-1272). The cubit holding the password is created here and closed with the dialog, and the password is hidden again
/// after [lapsPasswordVisibleFor], so nothing outlives it. Answers true when a password was revealed, so the caller can
/// reload the card (the reveal schedules a rotation).
Future<bool> showLocalAdminRevealDialog(BuildContext context, HostLocalAdmin host, LocalAdminGeneration generation) async =>
    await showDialog<bool>(
      context: context,
      builder: (_) => BlocProvider(
        create: (_) => LocalAdminRevealCubit(locator<RevealLocalAdminPassword>(), host.hostId, generation.generation),
        child: _RevealDialog(host: host, generation: generation),
      ),
    ) ??
    false;

class _RevealDialog extends StatefulWidget {
  const _RevealDialog({required this.host, required this.generation});

  final HostLocalAdmin host;
  final LocalAdminGeneration generation;

  @override
  State<_RevealDialog> createState() => _RevealDialogState();
}

class _RevealDialogState extends State<_RevealDialog> {
  final _reason = TextEditingController();
  final _hide = HideTimer();
  bool _shown = false;
  String? _copied;

  @override
  void initState() {
    super.initState();
    _reason.addListener(() => setState(() {}));
  }

  @override
  void dispose() {
    _hide.cancel();
    _reason.dispose();
    super.dispose();
  }

  void _show() {
    setState(() => _shown = true);
    _hide.start(() {
      if (mounted) setState(() => _shown = false);
    });
  }

  Future<void> _copy(String password) async {
    try {
      await Clipboard.setData(ClipboardData(text: password));
      if (mounted) setState(() => _copied = 'Copied.');
    } catch (_) {
      if (mounted) setState(() => _copied = 'Copy failed: show the password and copy it instead.');
    }
  }

  @override
  Widget build(BuildContext context) {
    final host = widget.host;
    final palette = context.palette;
    return BlocBuilder<LocalAdminRevealCubit, LocalAdminRevealState>(
      builder: (context, state) {
        final revealed = state.revealed;
        return AlertDialog(
          backgroundColor: palette.surface,
          shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(6), side: BorderSide(color: palette.border)),
          title: Text('Local administrator password', style: Theme.of(context).textTheme.titleLarge),
          content: SizedBox(
            width: 560,
            child: Column(
              mainAxisSize: MainAxisSize.min,
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text('${host.hostname} (${host.serialNumber})'),
                const SizedBox(height: 4),
                Text('Account ${widget.generation.accountName} · ${widget.generation.label}', style: AppTheme.mono(color: palette.text, size: 13)),
                const SizedBox(height: 16),
                if (revealed == null) ...[
                  KintsugiTextField(
                    key: const Key('laps-reason'),
                    controller: _reason,
                    hintText: 'Why is the password needed? For example, the ticket or the call.',
                    maxLines: 3,
                    minLines: 2,
                  ),
                  const SizedBox(height: 8),
                  const HintText(
                    "The reveal is recorded with your name and this reason on the host's activity timeline, and posted in chat "
                    '(the reason, never the password).',
                  ),
                  const SizedBox(height: 4),
                  const HintText('A revealed password is a used one: the PC replaces it at its next check-in after the delay in the settings.'),
                ] else ...[
                  Container(
                    key: const Key('laps-password'),
                    width: double.infinity,
                    padding: const EdgeInsets.all(12),
                    decoration: BoxDecoration(
                      color: palette.subtle,
                      borderRadius: BorderRadius.circular(6),
                      border: Border.all(color: palette.border),
                    ),
                    child: Text(
                      _shown ? groupPassword(revealed.password) : '•' * 24,
                      style: AppTheme.mono(color: palette.text, size: 18),
                    ),
                  ),
                  const SizedBox(height: 8),
                  Row(
                    children: [
                      SecondaryButton(
                        key: const Key('laps-show'),
                        label: _shown ? 'Hide' : 'Show',
                        onPressed: _shown ? () => setState(() => _shown = false) : _show,
                      ),
                      const SizedBox(width: 8),
                      SecondaryButton(key: const Key('laps-copy'), label: 'Copy', onPressed: () => _copy(revealed.password)),
                      if (_copied case final note?) ...[const SizedBox(width: 12), Flexible(child: HintText(note))],
                    ],
                  ),
                  const SizedBox(height: 8),
                  HintText(
                    revealed.rotatesBy == null
                        ? 'Recorded with your name. Hidden again after a minute.'
                        : 'Recorded with your name. Rotates by ${DateFormat('d MMM yyyy, HH:mm').format(revealed.rotatesBy!.toLocal())}. '
                            'Hidden again after a minute; if you copy it, clear your clipboard once you have used it.',
                  ),
                  if (!revealed.announced) ...[
                    const SizedBox(height: 8),
                    const AlertBox.info('The chat post did not go out. The reveal is on the host timeline.'),
                  ],
                ],
                if (state.error case final error?) ...[const SizedBox(height: 12), AlertBox.error(error)],
              ],
            ),
          ),
          actions: [
            SecondaryButton(
              key: const Key('laps-close'),
              label: 'Close',
              onPressed: () => Navigator.of(context).pop(revealed != null),
            ),
            if (revealed == null)
              PrimaryButton(
                key: const Key('laps-reveal'),
                label: 'Reveal',
                busy: state.busy,
                onPressed: LocalAdminRevealCubit.reasonIsEnough(_reason.text)
                    ? () => context.read<LocalAdminRevealCubit>().reveal(_reason.text)
                    : null,
              ),
          ],
        );
      },
    );
  }
}
