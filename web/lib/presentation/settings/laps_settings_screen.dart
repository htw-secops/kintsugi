import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/host.dart';
import '../../domain/entities/laps.dart';
import '../../domain/usecases/host_usecases.dart';
import '../../domain/usecases/laps_usecases.dart';
import '../laps/laps_cubits.dart';
import 'settings_state.dart';

/// Local admin (IP-1272): whether PCs keep a managed local administrator with a rotating, escrowed password, which PCs, the
/// account's name, the legacy accounts the Windows agent may delete, and how often it rotates. Off until switched on.
class LapsSettingsScreen extends StatelessWidget {
  const LapsSettingsScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => LapsSettingsCubit(locator<GetLapsSettings>(), locator<UpdateLapsSettings>())..load(),
        child: const _LapsForm(),
      );
}

class _LapsForm extends StatefulWidget {
  const _LapsForm();

  @override
  State<_LapsForm> createState() => _LapsFormState();
}

class _LapsFormState extends State<_LapsForm> {
  final _account = TextEditingController();
  final _retire = TextEditingController();
  final _days = TextEditingController();
  final _hours = TextEditingController();
  final _key = TextEditingController();
  LapsMode _mode = LapsMode.off;
  bool _allowRetire = false;
  Set<String> _pilot = {};
  List<HostSummary>? _hosts;

  @override
  void dispose() {
    for (final c in [_account, _retire, _days, _hours, _key]) {
      c.dispose();
    }
    super.dispose();
  }

  void _edited() => context.read<LapsSettingsCubit>().edited();

  /// Driven by a listener, not the builder: a builder that assigned to a controller would fight the cursor.
  void _hydrate(LapsSettings s) {
    _account.text = s.accountName;
    _retire.text = s.retireAccounts.join(', ');
    _days.text = s.rotateAfterDays.toString();
    _hours.text = s.rotateAfterRevealHours.toString();
    _key.text = s.kmsKeyVersion;
    setState(() {
      _mode = s.mode;
      _allowRetire = s.allowRetire;
      _pilot = {...s.pilotHostIds};
    });
  }

  Future<void> _loadHosts() async {
    if (_hosts != null || !locator.isRegistered<GetHosts>()) return;
    try {
      final hosts = await locator<GetHosts>()();
      if (mounted) setState(() => _hosts = hosts);
    } catch (_) {
      // The picker stays empty; the rest of the form still works.
    }
  }

  Future<void> _save() async {
    if (_allowRetire) {
      final sure = await showDialog<bool>(
        context: context,
        builder: (context) => AlertDialog(
          title: const Text('Allow deletion of old admin accounts?'),
          content: const Text(
            'With this on, the Windows agent deletes each account on the retire list from every PC that passes its checks. '
            'Deleting an account cannot be undone. Profile folders are kept.',
          ),
          actions: [
            SecondaryButton(key: const Key('laps-allow-cancel'), label: 'Cancel', onPressed: () => Navigator.of(context).pop(false)),
            PrimaryButton(key: const Key('laps-allow-confirm'), label: 'Save with deletion on', onPressed: () => Navigator.of(context).pop(true)),
          ],
        ),
      );
      if (sure != true || !mounted) return;
    }
    context.read<LapsSettingsCubit>().save(LapsSettings(
          mode: _mode,
          pilotHostIds: _pilot.toList(),
          accountName: _account.text.trim(),
          retireAccounts: [
            for (final name in _retire.text.split(RegExp(r'[,\s]+')))
              if (name.trim().isNotEmpty) name.trim(),
          ],
          allowRetire: _allowRetire,
          // Parsed leniently: the server holds the limits (1 to 365 days, 1 to 168 hours), and a copy here would only drift.
          rotateAfterDays: int.tryParse(_days.text) ?? 30,
          rotateAfterRevealHours: int.tryParse(_hours.text) ?? 24,
          kmsKeyVersion: _key.text.trim(),
        ));
  }

  Widget _text(TextEditingController c, SettingsState<LapsSettings> state, String property, {String? hint, double width = 360}) => SizedBox(
        width: width,
        child: KintsugiTextField(
          controller: c,
          hintText: hint,
          enabled: !state.saving,
          errorText: state.errorFor(property),
          onChanged: (_) => _edited(),
        ),
      );

  @override
  Widget build(BuildContext context) => BlocConsumer<LapsSettingsCubit, SettingsState<LapsSettings>>(
        listenWhen: (previous, current) => previous.value != current.value && current.value != null,
        listener: (context, state) => _hydrate(state.value!),
        builder: (context, state) {
          final value = state.value;
          if (_mode == LapsMode.pilot) _loadHosts();
          return PageScaffold(
            title: 'Local admin',
            subtitle: 'A managed local administrator on each PC with a random password. The PC encrypts it to a cloud key before '
                'sending it, so the server holds only ciphertext; each reveal is a decrypt that the cloud logs.',
            children: [
              if (state.error != null) AlertBox.error(state.error!),
              if (state.saved) const AlertBox.success('Local admin settings saved.'),
              const AlertBox.info(
                'Turn off the Laps.ps1 schedule in NinjaOne for the whole fleet before switching this on, or both would '
                'change the same account.',
              ),
              SettingsFormPanel(
                maxWidth: 640,
                children: [
                  LabelledField(
                    label: 'Run on',
                    hints: const [HintText('Off, only the pilot hosts below, or every workstation. Servers are never included.')],
                    child: KintsugiDropdown<LapsMode>(
                      value: _mode,
                      items: LapsMode.values,
                      labelOf: (m) => m.label,
                      onChanged: state.saving
                          ? null
                          : (next) {
                              setState(() => _mode = next);
                              _edited();
                            },
                    ),
                  ),
                  if (_mode == LapsMode.pilot) _pilotPicker(state),
                  LabelledField(
                    label: 'Account name',
                    hints: const [HintText('Created if missing. 1 to 20 lower-case letters, digits, _ or -; not a built-in account.')],
                    child: _text(_account, state, 'AccountName', hint: 'ith-admin'),
                  ),
                  LabelledField(
                    label: 'KMS key version',
                    hints: [
                      const HintText('The full name, ending /cryptoKeyVersions/N. The public key is fetched when you save a new one.'),
                      if (value != null && value.keyFingerprint.isNotEmpty)
                        HintText('${value.keyAlgorithm} · ${value.keyFingerprint}'),
                    ],
                    child: _text(_key, state, 'KmsKeyVersion', width: 560),
                  ),
                  LabelledField(
                    label: 'Rotate every (days)',
                    hints: const [HintText('1 to 365.')],
                    child: _text(_days, state, 'RotateAfterDays', width: 128),
                  ),
                  LabelledField(
                    label: 'Rotate after a reveal (hours)',
                    hints: const [HintText('1 to 168. A revealed password is replaced this long after it was read.')],
                    child: _text(_hours, state, 'RotateAfterRevealHours', width: 128),
                  ),
                  LabelledField(
                    label: 'Old admin accounts to retire (Windows)',
                    hints: const [HintText('Comma-separated, up to 10. For example itadmin, ithadmin.')],
                    child: _text(_retire, state, 'RetireAccounts'),
                  ),
                  KintsugiCheckbox(
                    label: 'Allow deletion of the accounts above (irreversible)',
                    value: _allowRetire,
                    onChanged: state.saving
                        ? (_) {}
                        : (on) {
                            setState(() => _allowRetire = on);
                            _edited();
                          },
                  ),
                  const HintText('Off by default. Turn it on only after the pilot has shown the managed account works.'),
                  if (value?.updatedBy != null) HintText('Last saved by ${value!.updatedBy}.'),
                  Align(
                    alignment: Alignment.centerLeft,
                    child: PrimaryButton(label: 'Save Local Admin Settings', busy: state.saving, onPressed: state.loading ? null : _save),
                  ),
                ],
              ),
            ],
          );
        },
      );

  Widget _pilotPicker(SettingsState<LapsSettings> state) {
    final hosts = _hosts;
    return LabelledField(
      label: 'Pilot hosts (${_pilot.length})',
      hints: const [HintText('Only these PCs rotate while Run on is Pilot hosts.')],
      child: hosts == null
          ? const HintText('Loading hosts…')
          : SizedBox(
              height: 220,
              child: ListView(
                children: [
                  for (final host in hosts)
                    KintsugiCheckbox(
                      key: ValueKey('laps-pilot-${host.id}'),
                      label: host.hostname,
                      value: _pilot.contains(host.id),
                      onChanged: state.saving
                          ? (_) {}
                          : (on) {
                              setState(() => on ? _pilot.add(host.id) : _pilot.remove(host.id));
                              _edited();
                            },
                    ),
                ],
              ),
            ),
    );
  }
}
