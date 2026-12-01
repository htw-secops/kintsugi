import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/settings.dart';
import '../../domain/repositories/repositories.dart';
import '../../domain/usecases/settings_usecases.dart';
import 'settings_state.dart';
import 'warranty_bloc.dart';

/// Settings > Warranty: the HP and Microsoft Surface credentials the server looks each device's warranty
/// end date up with, by serial number. The date then shows in a host's details panel and in Autonomy's
/// device health advice. The layout is the Outlook Signatures screen's; the secret fields are Vanta's.
class WarrantySettingsScreen extends StatelessWidget {
  const WarrantySettingsScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => WarrantyBloc(
          getSettings: locator<GetWarrantySettings>(),
          updateSettings: locator<UpdateWarrantySettings>(),
        )..add(const WarrantyRequested()),
        child: const _WarrantyForm(),
      );
}

class _WarrantyForm extends StatefulWidget {
  const _WarrantyForm();

  @override
  State<_WarrantyForm> createState() => _WarrantyFormState();
}

class _WarrantyFormState extends State<_WarrantyForm> {
  final _hpClientId = TextEditingController();
  final _hpClientSecret = TextEditingController();
  final _surfaceTenantId = TextEditingController();
  final _surfaceClientId = TextEditingController();
  final _surfaceClientSecret = TextEditingController();
  final _surfaceSubscriptionKey = TextEditingController();
  final _snipeItUrl = TextEditingController();
  final _snipeItToken = TextEditingController();
  bool _enabled = false;

  @override
  void dispose() {
    for (final controller in [
      _hpClientId,
      _hpClientSecret,
      _surfaceTenantId,
      _surfaceClientId,
      _surfaceClientSecret,
      _surfaceSubscriptionKey,
      _snipeItUrl,
      _snipeItToken,
    ]) {
      controller.dispose();
    }
    super.dispose();
  }

  void _hydrate(WarrantySettings settings) {
    _hpClientId.text = settings.hpClientId ?? '';
    _surfaceTenantId.text = settings.surfaceTenantId ?? '';
    _surfaceClientId.text = settings.surfaceClientId ?? '';
    _snipeItUrl.text = settings.snipeItUrl ?? '';
    // Never repopulate a secret, even after a save: the server never sends one, and echoing a submitted
    // one back would leave it sitting in the form.
    _hpClientSecret.clear();
    _surfaceClientSecret.clear();
    _surfaceSubscriptionKey.clear();
    _snipeItToken.clear();
    setState(() => _enabled = settings.enabled);
  }

  void _edited() => context.read<WarrantyBloc>().add(const WarrantyEdited());

  /// Blank means "keep the stored one", which the server reads from null.
  static String? _secret(TextEditingController controller) => controller.text.isEmpty ? null : controller.text;

  void _save() => context.read<WarrantyBloc>().add(WarrantySaveRequested(WarrantySettingsUpdate(
        enabled: _enabled,
        hpClientId: _hpClientId.text.trim(),
        hpClientSecret: _secret(_hpClientSecret),
        surfaceTenantId: _surfaceTenantId.text.trim(),
        surfaceClientId: _surfaceClientId.text.trim(),
        surfaceClientSecret: _secret(_surfaceClientSecret),
        surfaceSubscriptionKey: _secret(_surfaceSubscriptionKey),
        snipeItUrl: _snipeItUrl.text.trim(),
        snipeItToken: _secret(_snipeItToken),
      )));

  Widget _field(
    String label,
    TextEditingController controller,
    SettingsState<WarrantySettings> state,
    String property, {
    bool secret = false,
    bool stored = false,
  }) =>
      LabelledField(
        label: label,
        child: KintsugiTextField(
          controller: controller,
          obscureText: secret,
          hintText: stored ? 'Stored — leave blank to keep it' : null,
          errorText: state.errorFor(property),
          onChanged: (_) => _edited(),
        ),
      );

  @override
  Widget build(BuildContext context) => BlocConsumer<WarrantyBloc, SettingsState<WarrantySettings>>(
        // Hydrate on a changed *setting*, not on every read, so "Refresh Status" keeps an edit in progress;
        // and after every save, so a secret just sent leaves the form even when nothing else changed.
        listenWhen: (previous, current) =>
            current.value != null &&
            (!_sameSettings(previous.value, current.value!) || (current.saved && !previous.saved)),
        listener: (context, state) => _hydrate(state.value!),
        builder: (context, state) {
          final settings = state.value;
          return PageScaffold(
            title: 'Warranty',
            subtitle: 'Looks up each device\'s warranty end date from HP and Microsoft by serial number, and '
                'from Snipe-IT for anything they do not date. The date shows in a host\'s details and in '
                'Autonomy\'s device health advice.',
            children: [
              if (state.error != null) AlertBox.error(state.error!),
              if (state.saved) const AlertBox.success('Settings saved.'),
              SettingsColumns(
                form: SettingsFormPanel(
                  children: [
                    KintsugiCheckbox(
                      label: 'Look up warranty end dates',
                      value: _enabled,
                      onChanged: (value) {
                        setState(() => _enabled = value);
                        _edited();
                      },
                    ),
                    const HintText('Saving with this on starts a lookup within about a minute.'),
                    const SizedBox(height: 16),
                    const SubHeadingTight('HP'),
                    const HintText(
                      'Needs HP Warranty API credentials: register at developers.hp.com, then get approval '
                      'through HP.',
                    ),
                    if (settings != null && !settings.isHpConfigured)
                      const HintText('Not configured, so HP is skipped.'),
                    const SizedBox(height: 8),
                    _field('Client ID', _hpClientId, state, 'HpClientId'),
                    _field('Client secret', _hpClientSecret, state, 'HpClientSecret',
                        secret: true, stored: settings?.hasHpClientSecret ?? false),
                    const SubHeadingTight('Microsoft Surface'),
                    const HintText(
                      'Uses Microsoft\'s Surface API Management Service, which covers only Intune-enrolled '
                      'Surfaces. Microsoft approves access, and after enrolment the first data can take up to '
                      '5 business days.',
                    ),
                    if (settings != null && !settings.isSurfaceConfigured)
                      const HintText('Not configured, so Microsoft Surface is skipped.'),
                    const SizedBox(height: 8),
                    _field('Directory (tenant) ID', _surfaceTenantId, state, 'SurfaceTenantId'),
                    _field('Application (client) ID', _surfaceClientId, state, 'SurfaceClientId'),
                    _field('Client secret', _surfaceClientSecret, state, 'SurfaceClientSecret',
                        secret: true, stored: settings?.hasSurfaceClientSecret ?? false),
                    _field('Subscription key', _surfaceSubscriptionKey, state, 'SurfaceSubscriptionKey',
                        secret: true, stored: settings?.hasSurfaceSubscriptionKey ?? false),
                    const SubHeadingTight('Snipe-IT'),
                    const HintText(
                      'The fallback for any host neither manufacturer dated: Snipe-IT\'s warranty expiry, its '
                      'purchase date plus warranty months. A manufacturer\'s date always wins over it. Use a token '
                      'from a Snipe-IT user that can only view assets.',
                    ),
                    if (settings != null && !settings.isSnipeItConfigured)
                      const HintText('Not configured, so Snipe-IT is skipped.'),
                    const SizedBox(height: 8),
                    _field('Address (https://…)', _snipeItUrl, state, 'SnipeItUrl'),
                    _field('API token', _snipeItToken, state, 'SnipeItToken',
                        secret: true, stored: settings?.hasSnipeItToken ?? false),
                    Align(
                      alignment: Alignment.centerLeft,
                      child: PrimaryButton(
                        label: 'Save Settings',
                        busy: state.saving,
                        onPressed: state.loading ? null : _save,
                      ),
                    ),
                  ],
                ),
                aside: _LookupStatus(settings: settings, loading: state.loading),
              ),
            ],
          );
        },
      );

  static bool _sameSettings(WarrantySettings? a, WarrantySettings b) =>
      a != null &&
      a.enabled == b.enabled &&
      a.hpClientId == b.hpClientId &&
      a.surfaceTenantId == b.surfaceTenantId &&
      a.surfaceClientId == b.surfaceClientId &&
      a.snipeItUrl == b.snipeItUrl;
}

/// The last lookup, read-only.
class _LookupStatus extends StatelessWidget {
  const _LookupStatus({required this.settings, required this.loading});

  final WarrantySettings? settings;
  final bool loading;

  @override
  Widget build(BuildContext context) {
    final settings = this.settings;
    return SettingsAside(
      title: 'Last lookup',
      children: [
        if (settings == null)
          const HintText('Not read yet.')
        else ...[
          _row('When', settings.lastRunUtc == null ? const HintText('Never') : LocalTimestamp(settings.lastRunUtc)),
          _row('Summary', settings.lastRunSummary == null ? const NoValue() : Text(settings.lastRunSummary!)),
          _row('Surface enrolled', LocalTimestamp(settings.surfaceEnrolledUtc)),
          if (settings.lastError != null) ...[
            const SizedBox(height: 8),
            AlertBox.error(settings.lastError!),
          ],
          const SizedBox(height: 8),
          Text(settings.hostsWithWarrantyDate == 1
              ? '1 host has a warranty date'
              : '${settings.hostsWithWarrantyDate} hosts have a warranty date'),
        ],
        const SizedBox(height: 12),
        SecondaryButton(
          label: 'Refresh Status',
          busy: loading,
          onPressed: () => context.read<WarrantyBloc>().add(const WarrantyRequested()),
        ),
      ],
    );
  }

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
