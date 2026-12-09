import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/falcon_settings.dart';
import '../../domain/usecases/falcon_usecases.dart';
import '../hosts/hosts_format.dart';

/// The CrowdStrike Falcon API link: which hosts have open known-exploited vulnerabilities, as CrowdStrike sees them.
/// Without it every device page says "nothing is known yet". The secret is write-only, like the NVD key above.
// shortcut: plain widget state instead of a bloc, because the card has one form and no polling; move it to a bloc if it grows.
class FalconCard extends StatefulWidget {
  const FalconCard({super.key});

  @override
  State<FalconCard> createState() => _FalconCardState();
}

class _FalconCardState extends State<FalconCard> {
  final _clientId = TextEditingController();
  final _secret = TextEditingController();

  FalconSettings? _settings;
  bool _enabled = false;
  bool _clearSecret = false;
  bool _busy = false;
  String? _error;
  String? _note;

  @override
  void initState() {
    super.initState();
    _run(() => locator<GetFalconSettings>()());
  }

  @override
  void dispose() {
    _clientId.dispose();
    _secret.dispose();
    super.dispose();
  }

  Future<void> _run(Future<FalconSettings> Function() call, {String? note}) async {
    setState(() {
      _busy = true;
      _error = null;
      _note = null;
    });
    try {
      final settings = await call();
      if (!mounted) return;
      setState(() {
        _settings = settings;
        _enabled = settings.enabled;
        _clientId.text = settings.clientId ?? '';
        _secret.clear(); // never echoed back
        _clearSecret = false;
        _note = note;
      });
    } on ApiException catch (e) {
      if (mounted) setState(() => _error = e.message);
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  void _save() => _run(
        () => locator<UpdateFalconSettings>()(
          enabled: _enabled,
          clientId: _clientId.text.trim(),
          clientSecret: _secret.text,
          clearClientSecret: _clearSecret,
        ),
        note: 'CrowdStrike settings saved. Press "Sync now" to test them.',
      );

  String _status(FalconSettings s) {
    if (!s.isConfigured || !s.enabled) return 'Not set up. Device pages say "nothing is known yet".';
    if (s.lastSyncUtc == null) return 'Set up. No sync has run yet. Press "Sync now".';
    final when = hostRelativeAgo(s.lastSyncUtc) ?? '';
    return s.lastSyncStatus == 'ok'
        ? 'Last sync worked $when: ${s.lastSyncFindings ?? 0} open known-exploited finding(s).'
        : 'Last sync failed $when: ${s.lastError ?? 'no reason given'}';
  }

  @override
  Widget build(BuildContext context) {
    final settings = _settings;
    return SettingsFormPanel(
      maxWidth: double.infinity,
      children: [
        const SubHeadingTight('CrowdStrike Falcon'),
        if (_error != null) AlertBox.error(_error!),
        if (_note != null) AlertBox.success(_note!),
        if (settings != null) HintText(_status(settings)),
        KintsugiCheckbox(
          label: 'Read open known-exploited findings from CrowdStrike',
          value: _enabled,
          onChanged: (v) => setState(() => _enabled = v),
        ),
        LabelledField(
          label: 'API client ID',
          hints: const [
            HintText('Create an API client in CrowdStrike with read access to "Vulnerabilities" and "Hosts". '
                'The same client also installs the CrowdStrike sensor and tags devices, so give it "Sensor Download: Read" '
                'and "Hosts: Write" as well. Kintsugi writes only the device tag.'),
          ],
          child: KintsugiTextField(controller: _clientId, hintText: 'Client ID'),
        ),
        LabelledField(
          label: 'API client secret',
          child: KintsugiTextField(
            controller: _secret,
            obscureText: true,
            hintText: settings?.hasClientSecret == true ? 'Stored — leave blank to keep it' : 'Client secret',
          ),
        ),
        if (settings?.hasClientSecret == true)
          KintsugiCheckbox(
            label: 'Remove the stored secret',
            value: _clearSecret,
            onChanged: (v) => setState(() => _clearSecret = v),
          ),
        Row(
          children: [
            PrimaryButton(label: 'Save', busy: _busy, onPressed: settings == null ? null : _save),
            const SizedBox(width: 12),
            SecondaryButton(
              label: 'Sync now',
              onPressed: _busy || settings == null || !settings.isConfigured
                  ? null
                  : () => _run(() => locator<SyncFalconNow>()()),
            ),
          ],
        ),
      ],
    );
  }
}
