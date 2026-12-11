import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/usecases/bitlocker_key_usecases.dart';
import 'bitlocker_cubits.dart';
import 'bitlocker_reveal_dialog.dart';

/// Finds a BitLocker recovery key by the key ID a recovery screen shows, or by serial number or hostname, including keys
/// of hosts that have been removed (IP-1158). Opened from the Hosts page, beside its other tools; a removed host has no
/// host page, so this is the only way to its keys.
Future<void> showBitLockerKeyLookupDialog(BuildContext context) => showDialog<void>(
      context: context,
      builder: (_) => BlocProvider(
        create: (_) => BitLockerLookupCubit(locator<FindBitLockerKeys>()),
        child: const _LookupDialog(),
      ),
    );

/// Whether the lookup can be offered: false in a test that registers nothing.
bool get bitLockerKeyLookupAvailable => locator.isRegistered<FindBitLockerKeys>();

class _LookupDialog extends StatefulWidget {
  const _LookupDialog();

  @override
  State<_LookupDialog> createState() => _LookupDialogState();
}

class _LookupDialogState extends State<_LookupDialog> {
  final _search = TextEditingController();

  @override
  void dispose() {
    _search.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final cubit = context.read<BitLockerLookupCubit>();
    return BlocBuilder<BitLockerLookupCubit, BitLockerLookupState>(
      builder: (context, state) => AlertDialog(
        backgroundColor: palette.surface,
        shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(6), side: BorderSide(color: palette.border)),
        title: Text('Find a BitLocker recovery key', style: Theme.of(context).textTheme.titleLarge),
        content: SizedBox(
          width: 1000,
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              Row(
                children: [
                  Expanded(
                    child: KintsugiTextField(
                      key: const Key('bitlocker-search'),
                      controller: _search,
                      hintText: 'Key ID (the first 8 characters on the recovery screen), serial number or hostname',
                      onEditingComplete: () => cubit.search(_search.text),
                    ),
                  ),
                  const SizedBox(width: 8),
                  PrimaryButton(
                    key: const Key('bitlocker-search-go'),
                    label: 'Search',
                    busy: state.busy,
                    onPressed: () => cubit.search(_search.text),
                  ),
                ],
              ),
              const SizedBox(height: 12),
              if (state.error case final error?)
                AlertBox.error(error)
              else if (state.results case final results?)
                results.isEmpty
                    ? HintText('No escrowed key matches "${state.search}".')
                    : Flexible(
                        child: SingleChildScrollView(
                          child: bitLockerKeysTable(
                            context,
                            results,
                            showHost: true,
                            onReveal: (key) async {
                              if (await showBitLockerRevealDialog(context, key)) await cubit.refresh();
                            },
                          ),
                        ),
                      )
              else
                const HintText("Removed hosts' keys are found too: they are kept for 12 months after the host is removed."),
            ],
          ),
        ),
        actions: [SecondaryButton(label: 'Close', onPressed: () => Navigator.of(context).pop())],
      ),
    );
  }
}
