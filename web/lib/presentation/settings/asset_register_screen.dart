import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/settings.dart';
import '../../domain/usecases/settings_usecases.dart';
import 'asset_register_bloc.dart';
import 'settings_state.dart';

/// Where the asset register is pulled from, who may read host health and the Horizon feed back from Kintsugi, and whether the
/// hourly pull is working. Modelled on Outlook Signatures, which binds its token audience to its endpoint
/// URL for the same reason this does: a separate audience setting would let an administrator mint a token
/// for any other service and replay it there.
class AssetRegisterSettingsScreen extends StatelessWidget {
  const AssetRegisterSettingsScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => AssetRegisterBloc(
          getSettings: locator<GetAssetRegisterSettings>(),
          updateSettings: locator<UpdateAssetRegisterSettings>(),
          pull: locator<PullAssetRegister>(),
        )..add(const AssetRegisterRequested()),
        child: const _AssetRegisterForm(),
      );
}

class _AssetRegisterForm extends StatefulWidget {
  const _AssetRegisterForm();

  @override
  State<_AssetRegisterForm> createState() => _AssetRegisterFormState();
}

class _AssetRegisterFormState extends State<_AssetRegisterForm> {
  final _endpointUrl = TextEditingController();
  final _healthAudience = TextEditingController();
  final _healthCallers = TextEditingController();
  final _horizonCallers = TextEditingController();
  final _kevCallers = TextEditingController();
  final _removalCallers = TextEditingController();
  bool _enabled = false;

  @override
  void dispose() {
    _endpointUrl.dispose();
    _healthAudience.dispose();
    _healthCallers.dispose();
    _horizonCallers.dispose();
    _kevCallers.dispose();
    _removalCallers.dispose();
    super.dispose();
  }

  void _hydrate(AssetRegisterSettings settings) {
    _endpointUrl.text = settings.endpointUrl ?? '';
    _healthAudience.text = settings.healthAudience ?? '';
    _healthCallers.text = settings.healthCallers.join('\n');
    _horizonCallers.text = settings.horizonCallers.join('\n');
    _kevCallers.text = settings.kevCallers.join('\n');
    _removalCallers.text = settings.removalCallers.join('\n');
    setState(() => _enabled = settings.enabled);
  }

  void _edited() => context.read<AssetRegisterBloc>().add(const AssetRegisterEdited());

  static List<String> _lines(TextEditingController c) => [
        for (final caller in c.text.split(RegExp(r'[\n,;]')))
          if (caller.trim().isNotEmpty) caller.trim(),
      ];

  void _save() => context.read<AssetRegisterBloc>().add(AssetRegisterSaveRequested(
        enabled: _enabled,
        endpointUrl: _endpointUrl.text.trim(),
        healthAudience: _healthAudience.text.trim(),
        // One per line; a pasted comma- or semicolon-separated list works too.
        healthCallers: _lines(_healthCallers),
        horizonCallers: _lines(_horizonCallers),
        kevCallers: _lines(_kevCallers),
        removalCallers: _lines(_removalCallers),
      ));

  /// The callers' error, whether the server keyed it on the list or on one entry of it (`HealthCallers[1]`).
  static String? _callersError(SettingsState<AssetRegisterSettings> state) =>
      state.errorFor('HealthCallers') ??
      [
        for (final entry in state.fieldErrors.entries)
          if (entry.key.toLowerCase().startsWith('healthcallers[') && entry.value.isNotEmpty) entry.value.first,
      ].firstOrNull;

  static String? _horizonCallersError(SettingsState<AssetRegisterSettings> state) =>
      state.errorFor('HorizonCallers') ??
      [
        for (final entry in state.fieldErrors.entries)
          if (entry.key.toLowerCase().startsWith('horizoncallers[') && entry.value.isNotEmpty) entry.value.first,
      ].firstOrNull;

  static String? _kevCallersError(SettingsState<AssetRegisterSettings> state) =>
      state.errorFor('KevCallers') ??
      [
        for (final entry in state.fieldErrors.entries)
          if (entry.key.toLowerCase().startsWith('kevcallers[') && entry.value.isNotEmpty) entry.value.first,
      ].firstOrNull;

  static String? _removalCallersError(SettingsState<AssetRegisterSettings> state) =>
      state.errorFor('RemovalCallers') ??
      [
        for (final entry in state.fieldErrors.entries)
          if (entry.key.toLowerCase().startsWith('removalcallers[') && entry.value.isNotEmpty) entry.value.first,
      ].firstOrNull;

  Widget _text(TextEditingController controller, SettingsState<AssetRegisterSettings> state, String property,
          {String? hintText}) =>
      KintsugiTextField(
        controller: controller,
        hintText: hintText,
        errorText: state.errorFor(property),
        onChanged: (_) => _edited(),
      );

  @override
  Widget build(BuildContext context) => BlocConsumer<AssetRegisterBloc, AssetRegisterState>(
        // Hydrate on a changed *setting*, not on every read: "Refresh Status" and "Pull now" re-read the same
        // settings with a new pull time, and must not throw away an edit in progress.
        listenWhen: (previous, current) =>
            current.settings.value != null && !_sameSettings(previous.settings.value, current.settings.value!),
        listener: (context, state) => _hydrate(state.settings.value!),
        builder: (context, state) {
          final settings = state.settings;
          return PageScaffold(
            title: 'Asset Register',
            subtitle: 'Where device records are pulled from. The server reads the register every hour. For a '
                'host the register lists, its location (office, else site) and assigned person come from the '
                'register, and a CSV import no longer changes them.',
            children: [
              if (settings.error != null) AlertBox.error(settings.error!),
              if (settings.saved) const AlertBox.success('Settings saved.'),
              SettingsColumns(
                form: SettingsFormPanel(
                  children: [
                    KintsugiCheckbox(
                      label: 'Pull from the asset register',
                      value: _enabled,
                      onChanged: (value) {
                        setState(() => _enabled = value);
                        _edited();
                      },
                    ),
                    const HintText('Switching this off stops the pull and keeps every record already held.'),
                    LabelledField(
                      label: 'Register URL',
                      hints: const [
                        HintText("The register's device feed. https only: this server sends it an ID token for its own identity."),
                        HintText(
                          "The token's audience is this URL, exactly as saved here, so the register must expect exactly "
                          'this string as its audience. There is no separate audience to set.',
                        ),
                      ],
                      child: _text(_endpointUrl, settings, 'EndpointUrl', hintText: 'https://register.example.com/v1/register'),
                    ),
                    LabelledField(
                      label: 'Audience for callers',
                      hints: const [
                        HintText(
                          "The audience a caller's ID token must carry to read from Kintsugi, for host health and for the "
                          'Horizon compliance feed alike. This is what Kintsugi accepts, not what it sends.',
                        ),
                      ],
                      child: _text(_healthAudience, settings, 'HealthAudience'),
                    ),
                    LabelledField(
                      label: 'Host-health callers',
                      hints: const [
                        HintText(
                          'Service-account emails allowed to read host health, one per line. Empty refuses everyone.',
                        ),
                      ],
                      child: KintsugiTextField(
                        controller: _healthCallers,
                        minLines: 3,
                        maxLines: 8,
                        keyboardType: TextInputType.multiline,
                        hintText: 'reader@project.example.com',
                        errorText: _callersError(settings),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    LabelledField(
                      label: 'Horizon compliance feed callers',
                      hints: const [
                        HintText(
                          'Service-account emails allowed to read the Horizon compliance feed, one per line. '
                          'A separate list from the one above: being allowed host health does not allow this. '
                          'With none listed, nobody can read it.',
                        ),
                      ],
                      child: KintsugiTextField(
                        controller: _horizonCallers,
                        minLines: 3,
                        maxLines: 8,
                        keyboardType: TextInputType.multiline,
                        hintText: 'reader@project.example.com',
                        errorText: _horizonCallersError(settings),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    LabelledField(
                      label: 'Known-exploited findings callers',
                      hints: const [
                        HintText(
                          'Service-account emails allowed to read the known-exploited findings feed, one per line. '
                          'A separate list from the one above: being allowed host health does not allow this. '
                          'With none listed, nobody can read it.',
                        ),
                      ],
                      child: KintsugiTextField(
                        controller: _kevCallers,
                        minLines: 3,
                        maxLines: 8,
                        keyboardType: TextInputType.multiline,
                        hintText: 'reader@project.example.com',
                        errorText: _kevCallersError(settings),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    LabelledField(
                      label: 'May remove hosts (device decommission)',
                      hints: const [
                        HintText(
                          'Service-account emails, one per line. Each listed caller can make Kintsugi uninstall its agent '
                          'from any end-user device by serial. A separate list from the others; servers are never removed this way. '
                          'With none listed, nobody can.',
                        ),
                      ],
                      child: KintsugiTextField(
                        controller: _removalCallers,
                        minLines: 3,
                        maxLines: 8,
                        keyboardType: TextInputType.multiline,
                        hintText: 'decommission@project.example.com',
                        errorText: _removalCallersError(settings),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    Align(
                      alignment: Alignment.centerLeft,
                      child: PrimaryButton(
                        label: 'Save Settings',
                        busy: settings.saving,
                        onPressed: settings.loading ? null : _save,
                      ),
                    ),
                  ],
                ),
                aside: _PullStatus(state: state),
              ),
            ],
          );
        },
      );

  static bool _sameSettings(AssetRegisterSettings? a, AssetRegisterSettings b) =>
      a != null &&
      a.enabled == b.enabled &&
      a.endpointUrl == b.endpointUrl &&
      a.healthAudience == b.healthAudience &&
      a.healthCallers.join('\n') == b.healthCallers.join('\n') &&
      a.horizonCallers.join('\n') == b.horizonCallers.join('\n') &&
      a.kevCallers.join('\n') == b.kevCallers.join('\n') &&
      a.removalCallers.join('\n') == b.removalCallers.join('\n');
}

/// The last pull, read-only, and "Pull now". A pull that fails keeps every record, so "Error" beside a
/// non-zero count of records held means hosts still show the last good answer, not none.
class _PullStatus extends StatelessWidget {
  const _PullStatus({required this.state});

  final AssetRegisterState state;

  @override
  Widget build(BuildContext context) {
    final settings = state.settings.value;
    final bloc = context.read<AssetRegisterBloc>();
    return SettingsAside(
      title: 'Last pull',
      children: [
        if (settings == null)
          const HintText('Not read yet.')
        else ...[
          _row('Status', _statusChip(settings.lastPullStatus)),
          _row('When', settings.lastPullUtc == null ? const HintText('Never') : LocalTimestamp(settings.lastPullUtc)),
          _row('Count', settings.lastPullCount == null ? const NoValue() : Text('${settings.lastPullCount}')),
          _row('Records held', Text('${settings.heldCount}')),
          if (settings.lastError != null) ...[
            const SizedBox(height: 8),
            AlertBox.error(settings.lastError!),
          ],
          const SizedBox(height: 8),
          const HintText(
            'A pull that fails, is refused, answers "disabled", or brings back fewer than half the records held '
            'changes nothing: every record is kept. "Disabled" means the register has no data to give, never that '
            'every device is unassigned.',
          ),
        ],
        if (_pullOutcome() case final outcome?) ...[const SizedBox(height: 12), outcome],
        const SizedBox(height: 12),
        Wrap(
          spacing: 8,
          runSpacing: 8,
          children: [
            SecondaryButton(
              label: 'Pull now',
              busy: state.pulling,
              onPressed: state.settings.loading ? null : () => bloc.add(const AssetRegisterPullRequested()),
            ),
            SecondaryButton(
              label: 'Refresh Status',
              busy: state.settings.loading && !state.pulling,
              onPressed: () => bloc.add(const AssetRegisterRequested()),
            ),
          ],
        ),
      ],
    );
  }

  /// What the last "Pull now" did, in words.
  Widget? _pullOutcome() {
    if (state.pullError != null) return AlertBox.error('Pull now failed: ${state.pullError}');
    if (!state.pulled) return null;
    final result = state.pullResult;
    return switch (result?.status) {
      null => const AlertBox.info('The pull is switched off here, so nothing was pulled. Save it switched on first.'),
      'ok' => AlertBox.success('Pulled ${result!.count} asset record${result.count == 1 ? '' : 's'}.'),
      'disabled' => const AlertBox.info('The register answered "disabled". Nothing changed: every record is kept.'),
      _ => AlertBox.error('${result!.error ?? 'The pull failed.'} Nothing changed: every record is kept.'),
    };
  }

  static Widget _statusChip(String? status) => switch (status) {
        'ok' => const StatusChip('OK', statusKey: 'up-to-date'),
        'disabled' => const StatusChip('Disabled by register', statusKey: 'mapping-not-applicable'),
        'error' => const StatusChip('Error', statusKey: 'patch-failed'),
        null => const HintText('No pull yet'),
        final other => Text(other),
      };

  static Widget _row(String label, Widget value) => Padding(
        padding: const EdgeInsets.only(bottom: 6),
        child: Row(
          children: [
            SizedBox(width: 110, child: HintText(label)),
            Flexible(child: value),
          ],
        ),
      );
}
