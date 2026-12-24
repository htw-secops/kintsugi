import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/settings.dart';
import '../../domain/usecases/settings_usecases.dart';
import '../autonomy/falcon_repair_route_panel.dart';
import '../hosts/hosts_format.dart' show hostRelativeAgo;
import 'falcon_bloc.dart';
import 'settings_state.dart';

/// The CrowdStrike Falcon API client Kintsugi uses to tag hosts and download the sensor installer, and which browsers it may update.
///
/// Kintsugi stopped reading CrowdStrike's vulnerability findings on 16 Dec, so "Vulnerabilities: Read" is no longer a
/// scope. The API client checks hosts ("Hosts: Read"), tags them (`FalconHostTagger`, "Hosts: Write") and downloads the
/// sensor installer ("Sensor Download: Read"); the hint below lists those. The cloud region is always chosen: a blank
/// address no longer means US-1. The last connection problem and the last time it worked are shown under Connection.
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

    // Always sent, never blank: the server refuses an empty address and says to choose the region.
    final address = _apiBaseUrl.text.trim();

    context.read<FalconSettingsBloc>().add(FalconSettingsSaveRequested(
          enabled: _enabled,
          clientId: _clientId.text.trim(),
          clientSecret: _clientSecret.text.isEmpty ? null : _clientSecret.text,
          clearClientSecret: _clearClientSecret,
          apiBaseUrl: address,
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
            subtitle: 'The CrowdStrike Falcon API client Kintsugi uses to tag hosts and to download the sensor installer, '
                'when those are used. Known-exploited vulnerabilities now come from CISA and VulnCheck, not from CrowdStrike.',
            children: [
              if (state.error != null) AlertBox.error(state.error!),
              if (state.saved) const AlertBox.success('CrowdStrike settings saved.'),
              const FalconRepairScopeNote(),
              const SizedBox(height: 20),
              SettingsColumns(
                form: SettingsFormPanel(
                  maxWidth: double.infinity,
                  children: [
                    const SubHeadingTight('Connection'),
                    const SizedBox(height: 16),
                    if (settings != null && settings.lastError != null)
                      AlertBox.error('${settings.lastError!}'
                          '${settings.lastErrorUtc == null ? '' : ' (${hostRelativeAgo(settings.lastErrorUtc)})'}'),
                    if (settings != null && settings.lastError == null && settings.lastConnectedUtc != null)
                      AlertBox.success('Connected ${hostRelativeAgo(settings.lastConnectedUtc)}.'),
                    LabelledField(
                      label: 'API client ID',
                      hints: const [
                        HintText('From Falcon: Support and resources > API clients and keys. Always needed: '
                            '"Hosts: Read". Also needed if used: "Hosts: Write" to tag hosts, and '
                            '"Sensor Download: Read" to install the sensor. This one client is shared by all of them.'),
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
                        HintText('Required: the cloud region your tenant is on. US-1 is https://api.crowdstrike.com, '
                            'US-2 https://api.us-2.crowdstrike.com, EU-1 https://api.eu-1.crowdstrike.com, '
                            'US-GOV-1 https://api.laggar.gcw.crowdstrike.com. '
                            'Only CrowdStrike\'s own api.* addresses are accepted. Changing the address removes the '
                            'stored secret, so enter it again with the new address.'
                            '${settings?.isApiBaseUrlDefault == true ? ' No region has been chosen yet.' : ''}'),
                      ],
                      child: KintsugiTextField(
                        controller: _apiBaseUrl,
                        hintText: 'Required, for example https://api.eu-1.crowdstrike.com',
                        errorText: state.errorFor('ApiBaseUrl'),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    const SubHeadingTight('Browser updates'),
                    const HintText('Off by default. When CISA or VulnCheck lists an exploited vulnerability for '
                        'one of these browsers and the installed version is older than the newest one Kintsugi knows, '
                        'Kintsugi may update it and relaunch it. A browser another tool already patches is left '
                        'alone.'),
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
                aside: SettingsAside(
                  title: 'How it works',
                  children: [
                    const HintText('Kintsugi no longer reads vulnerability findings from Falcon. The API client is used only to '
                        'tag hosts that stay behind on patches and to download the sensor installer.'),
                    const SizedBox(height: 10),
                    // IP-1320: the hourly read of Falcon's device list, for the Hosts page's CrowdStrike column and the Autonomy
                    // page's Coverage panel. It needs "Hosts: Read" only and never writes to Falcon.
                    const HintText('Kintsugi also reads Falcon\'s list of devices every hour (read-only, "Hosts: Read") to show each '
                        'host\'s CrowdStrike status and to find devices that are in CrowdStrike but not in Kintsugi.'),
                    const SizedBox(height: 6),
                    if (settings != null && settings.enabled)
                      HintText(
                        key: const Key('falcon-device-list'),
                        _deviceListLine(settings),
                      ),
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

/// "Device list last read": when, and how many devices it held, or why the last read failed (IP-1320).
String _deviceListLine(FalconSettings s) {
  final at = s.lastSyncUtc == null ? null : DateFormat('d MMM yyyy HH:mm').format(s.lastSyncUtc!.toLocal());
  if (at == null) return 'Device list last read: not yet.';
  if (s.lastSyncStatus == 'error') return 'Device list last read: $at failed. ${s.lastError ?? ''}'.trim();
  return 'Device list last read: $at, ${s.lastSyncDevices ?? 0} devices.';
}
