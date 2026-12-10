import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/settings.dart';
import '../../domain/usecases/settings_usecases.dart';
import 'falcon_bloc.dart';
import 'settings_state.dart';

/// The CrowdStrike Falcon API client Kintsugi reads known-exploited findings with, and how the last sync went.
///
/// The findings sync only reads (the "Vulnerabilities: Read" and "Hosts: Read" scopes), but the same API client also
/// tags hosts (`FalconHostTagger`, "Hosts: Write") and downloads the sensor installer ("Sensor Download: Read"), so the
/// hint below lists every scope. The server syncs on its own timer, so there is no Sync now button here.
class FalconSettingsScreen extends StatelessWidget {
  const FalconSettingsScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => FalconSettingsBloc(
          getSettings: locator<GetFalconSettings>(),
          updateSettings: locator<UpdateFalconSettings>(),
        )..add(const FalconSettingsRequested()),
        child: const _FalconForm(),
      );
}

/// The browsers Kintsugi has an updater for, as the server names them (`KevAppCatalog`).
const _browsers = {'chrome': 'Google Chrome', 'edge': 'Microsoft Edge'};

class _FalconForm extends StatefulWidget {
  const _FalconForm();

  @override
  State<_FalconForm> createState() => _FalconFormState();
}

class _FalconFormState extends State<_FalconForm> {
  final _clientId = TextEditingController();
  final _clientSecret = TextEditingController();
  final _apiBaseUrl = TextEditingController();
  final _graceHours = TextEditingController();

  bool _enabled = false;
  bool _clearClientSecret = false;
  Set<String> _browserApps = {};
  String? _graceError;

  @override
  void dispose() {
    _clientId.dispose();
    _clientSecret.dispose();
    _apiBaseUrl.dispose();
    _graceHours.dispose();
    super.dispose();
  }

  void _hydrate(FalconSettings settings) {
    _clientId.text = settings.clientId;
    // The effective address, default included, so the operator sees which Falcon cloud this server is pointed at.
    _apiBaseUrl.text = settings.apiBaseUrl;
    _graceHours.text = settings.graceHours.toString();
    // Never put the secret back, even after a save: the server never sent it.
    _clientSecret.clear();
    setState(() {
      _enabled = settings.enabled;
      _clearClientSecret = false;
      _browserApps = settings.browserUpdateApps.toSet();
      _graceError = null;
    });
  }

  void _edited() {
    if (_graceError != null) setState(() => _graceError = null);
    context.read<FalconSettingsBloc>().add(const FalconSettingsEdited());
  }

  void _save(FalconSettings? current) {
    final graceText = _graceHours.text.trim();
    final grace = graceText.isEmpty ? null : int.tryParse(graceText);
    // Text that is not a number must not be sent as null, which the server reads as "keep the stored value" and
    // would report as saved.
    if (graceText.isNotEmpty && grace == null) {
      setState(() => _graceError = 'Enter a whole number of hours.');
      return;
    }

    final address = _apiBaseUrl.text.trim();
    // An untouched default is sent as empty so it stays "the default" rather than becoming a stored copy of it.
    final keepsDefault = current != null && current.isApiBaseUrlDefault && address == current.apiBaseUrl;

    context.read<FalconSettingsBloc>().add(FalconSettingsSaveRequested(
          enabled: _enabled,
          clientId: _clientId.text.trim(),
          clientSecret: _clientSecret.text.isEmpty ? null : _clientSecret.text,
          clearClientSecret: _clearClientSecret,
          apiBaseUrl: keepsDefault ? '' : address,
          graceHours: grace,
          browserUpdateApps: _browserApps.toList()..sort(),
        ));
  }

  @override
  Widget build(BuildContext context) => BlocConsumer<FalconSettingsBloc, SettingsState<FalconSettings>>(
        // Also after a save that returned the same settings, so a secret that was just stored leaves the field.
        listenWhen: (previous, current) =>
            current.value != null && (previous.value != current.value || (!previous.saved && current.saved)),
        listener: (context, state) => _hydrate(state.value!),
        builder: (context, state) {
          final settings = state.value;
          return PageScaffold(
            title: 'CrowdStrike',
            subtitle: 'Lets Kintsugi read which known-exploited (CISA KEV) vulnerabilities CrowdStrike Falcon still '
                'reports as open on each device. The findings sync only reads from Falcon. The same API client also tags hosts '
                'and downloads the sensor installer, when those are used.',
            children: [
              if (state.error != null) AlertBox.error(state.error!),
              if (state.saved) const AlertBox.success('CrowdStrike settings saved.'),
              if (settings != null) _StatusPanel(settings: settings),
              const SizedBox(height: 20),
              SettingsColumns(
                form: SettingsFormPanel(
                  maxWidth: double.infinity,
                  children: [
                    const SubHeadingTight('Connection'),
                    KintsugiCheckbox(
                      label: 'Read known-exploited findings from CrowdStrike',
                      value: _enabled,
                      onChanged: (value) {
                        setState(() => _enabled = value);
                        _edited();
                      },
                    ),
                    if (settings != null && settings.enabled && !settings.isConfigured)
                      const AlertBox.error('Switched on, but the client ID or secret is missing. Nothing is being read.'),
                    const SizedBox(height: 16),
                    LabelledField(
                      label: 'API client ID',
                      hints: const [
                        HintText('From Falcon: Support and resources > API clients and keys. Always needed: '
                            '"Vulnerabilities: Read" and "Hosts: Read". Also needed if used: "Hosts: Write" to tag '
                            'hosts, and "Sensor Download: Read" to install the sensor. This one client is shared by '
                            'all of them.'),
                      ],
                      child: KintsugiTextField(
                        controller: _clientId,
                        errorText: state.errorFor('ClientId'),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    LabelledField(
                      label: 'API client secret',
                      hints: const [
                        HintText('Falcon shows it once. It is never sent back to this screen.'),
                      ],
                      child: KintsugiTextField(
                        controller: _clientSecret,
                        obscureText: true,
                        hintText: settings?.hasClientSecret == true ? 'Stored. Leave blank to keep it' : 'Required',
                        errorText: state.errorFor('ClientSecret'),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    if (settings?.hasClientSecret == true)
                      KintsugiCheckbox(
                        label: 'Remove the stored secret',
                        value: _clearClientSecret,
                        onChanged: (value) {
                          setState(() => _clearClientSecret = value);
                          _edited();
                        },
                      ),
                    LabelledField(
                      label: 'Falcon API address',
                      hints: [
                        HintText('Use the cloud your tenant is on, for example https://api.us-2.crowdstrike.com. '
                            'Only CrowdStrike\'s own api.* addresses are accepted. Changing the address removes the '
                            'stored secret, so enter it again with the new address.'
                            '${settings?.isApiBaseUrlDefault == true ? ' Currently using the default.' : ''}'),
                      ],
                      child: KintsugiTextField(
                        controller: _apiBaseUrl,
                        hintText: 'https://api.crowdstrike.com',
                        errorText: state.errorFor('ApiBaseUrl'),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    const SubHeadingTight('Mismatch'),
                    LabelledField(
                      label: 'Grace period (hours)',
                      hints: const [
                        HintText('Falcon can take hours to close a finding after a restart. A device Kintsugi calls '
                            'compliant is flagged as a mismatch only after Falcon still shows the finding open this '
                            'long. 1 to 336.'),
                      ],
                      child: KintsugiTextField(
                        controller: _graceHours,
                        hintText: '48',
                        errorText: _graceError ?? state.errorFor('GraceHours'),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    const SubHeadingTight('Browser updates'),
                    const HintText('Off by default. When a known-exploited finding names one of these browsers, '
                        'Kintsugi may update it and relaunch it. A browser another tool already patches is left '
                        'alone, and every other product is only reported.'),
                    for (final entry in _browsers.entries)
                      KintsugiCheckbox(
                        label: entry.value,
                        value: _browserApps.contains(entry.key),
                        onChanged: (value) {
                          setState(() => value ? _browserApps.add(entry.key) : _browserApps.remove(entry.key));
                          _edited();
                        },
                      ),
                  ],
                ),
                aside: const SettingsAside(
                  title: 'How it works',
                  children: [
                    HintText('Kintsugi asks Falcon for open findings that CISA lists as known-exploited and matches '
                        'each to a device by Falcon device id, serial number or name. A device it cannot match is '
                        'counted, not acted on.'),
                    SizedBox(height: 12),
                    HintText('The sync runs on the server\'s own timer. If a sync fails, the findings already held '
                        'stay and patching goes on.'),
                    SizedBox(height: 12),
                    AlertBox.info('Until a sync has worked, "nothing open" means "nothing is known".'),
                  ],
                ),
              ),
              const SizedBox(height: 24),
              Align(
                alignment: Alignment.centerLeft,
                child: PrimaryButton(
                  label: 'Save',
                  busy: state.saving,
                  // No settings means the load failed: saving then would send an empty form over the real ones.
                  onPressed: state.loading || settings == null ? null : () => _save(settings),
                ),
              ),
            ],
          );
        },
      );
}

class _StatusPanel extends StatelessWidget {
  const _StatusPanel({required this.settings});

  final FalconSettings settings;

  @override
  Widget build(BuildContext context) {
    final failed = settings.lastSyncStatus == 'error';
    final never = settings.lastSyncUtc == null;
    return SettingsFormPanel(
      maxWidth: double.infinity,
      children: [
        const SubHeadingTight('Last sync'),
        if (never)
          const HintText('No sync has run yet.')
        else if (failed)
          AlertBox.error('${settings.lastError ?? 'The last sync did not complete.'} The findings already held are kept.')
        else
          HintText('Read ${settings.lastSyncFindings ?? 0} finding(s). '
              '${settings.lastSyncUnmatched ?? 0} on devices Kintsugi does not manage, '
              '${settings.lastSyncStale ?? 0} on old device records.'),
        if (settings.lastSyncUtc != null) ...[
          const SizedBox(height: 6),
          Row(children: [const HintText('Finished '), LocalTimestamp(settings.lastSyncUtc)]),
        ],
      ],
    );
  }
}
