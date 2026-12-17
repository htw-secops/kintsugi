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
import 'device_investigation_cubit.dart';

/// Turns on Kintsugi's own investigation of Unstable devices, and names the Slack webhook it reports to.
/// Modelled on the Vanta screen: a write-only credential beside this server's own address. The server's
/// half is "Automatic investigation" in `src/CLAUDE.md`.
class DeviceInvestigationSettingsScreen extends StatelessWidget {
  const DeviceInvestigationSettingsScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => DeviceInvestigationCubit(
          getSettings: locator<GetDeviceInvestigationSettings>(),
          updateSettings: locator<UpdateDeviceInvestigationSettings>(),
          sendTest: locator<SendDeviceInvestigationTestAlert>(),
        )..load(),
        child: const _Form(),
      );
}

/// The address this page was opened on, as the default for the alert's link. Empty off the web (under
/// `flutter test` the base is a file: URI, whose `origin` throws).
String _pageOrigin() => Uri.base.isScheme('http') || Uri.base.isScheme('https') ? Uri.base.origin : '';

class _Form extends StatefulWidget {
  const _Form();

  @override
  State<_Form> createState() => _FormState();
}

class _FormState extends State<_Form> {
  final _webhook = TextEditingController();
  final _cveWebhook = TextEditingController();
  final _consoleBaseUrl = TextEditingController();
  bool _enabled = false;
  bool _scheduleMemoryTest = false;
  bool _installDeviceUpdates = true;
  bool _repairSystemFiles = true;
  bool _reinstallWindows = true;
  bool _installMakerBios = false;

  @override
  void dispose() {
    _webhook.dispose();
    _cveWebhook.dispose();
    _consoleBaseUrl.dispose();
    super.dispose();
  }

  void _hydrate(DeviceInvestigationSettings settings) {
    _consoleBaseUrl.text = settings.consoleBaseUrl ?? _pageOrigin();
    // Never echo the webhook back, even one just saved: it is a credential the page was never given.
    _webhook.clear();
    _cveWebhook.clear();
    setState(() {
      _enabled = settings.enabled;
      _scheduleMemoryTest = settings.scheduleMemoryTest;
      _installDeviceUpdates = settings.installDeviceUpdates;
      _repairSystemFiles = settings.repairSystemFiles;
      _reinstallWindows = settings.reinstallWindows;
      _installMakerBios = settings.installMakerBios;
    });
  }

  void _edited() => context.read<DeviceInvestigationCubit>().edited();

  void _save({bool clearSlackWebhook = false, bool clearCveAlertWebhook = false}) {
    final webhook = _webhook.text.trim();
    final cveWebhook = _cveWebhook.text.trim();
    context.read<DeviceInvestigationCubit>().save(
          enabled: _enabled,
          slackWebhookUrl: clearSlackWebhook || webhook.isEmpty ? null : webhook,
          consoleBaseUrl: _consoleBaseUrl.text.trim(),
          scheduleMemoryTest: _scheduleMemoryTest,
          installDeviceUpdates: _installDeviceUpdates,
          repairSystemFiles: _repairSystemFiles,
          reinstallWindows: _reinstallWindows,
          installMakerBios: _installMakerBios,
          clearSlackWebhook: clearSlackWebhook,
          cveAlertWebhookUrl: clearCveAlertWebhook || cveWebhook.isEmpty ? null : cveWebhook,
          clearCveAlertWebhook: clearCveAlertWebhook,
        );
  }

  @override
  Widget build(BuildContext context) => BlocConsumer<DeviceInvestigationCubit, DeviceInvestigationState>(
        // Also on every successful save, so a replaced webhook leaves the field even when the answer is unchanged.
        listenWhen: (previous, current) =>
            current.settings.value != null &&
            (previous.settings.value != current.settings.value || (current.settings.saved && !previous.settings.saved)),
        listener: (context, state) => _hydrate(state.settings.value!),
        builder: (context, state) {
          final settings = state.settings.value;
          final hasWebhook = settings?.hasSlackWebhook ?? false;
          final hasCveWebhook = settings?.hasCveAlertWebhook ?? false;
          final busy = state.settings.loading || state.settings.saving;

          return PageScaffold(
            title: 'Device Investigation',
            subtitle: 'When a device turns Unstable (three or more unexpected shutdowns in 7 days, or a fatal '
                'hardware error in 30), Kintsugi investigates it and works through its repairs one at a time: on a Windows PC '
                'the driver and firmware updates, then a repair of Windows\' system files and the disk, then Windows reinstalled '
                'over itself. Slack is told only when the hardware names a failing part or every repair has been tried.',
            children: [
              if (state.settings.error != null) AlertBox.error(state.settings.error!),
              if (state.settings.saved) const AlertBox.success('Device investigation settings saved.'),
              SettingsColumns(
                form: SettingsFormPanel(
                  maxWidth: double.infinity,
                  children: [
                    const SubHeadingTight('Investigation'),
                    KintsugiCheckbox(
                      label: 'Investigate unstable devices automatically',
                      value: _enabled,
                      onChanged: (value) {
                        setState(() => _enabled = value);
                        _edited();
                      },
                    ),
                    const SizedBox(height: 16),
                    const SubHeadingTight('Fixes on Windows PCs'),
                    KintsugiCheckbox(
                      label: 'Schedule a memory test for the next restart',
                      value: _scheduleMemoryTest,
                      onChanged: (value) {
                        setState(() => _scheduleMemoryTest = value);
                        _edited();
                      },
                    ),
                    KintsugiCheckbox(
                      label: 'Install the driver and firmware updates Windows Update offers',
                      value: _installDeviceUpdates,
                      onChanged: (value) {
                        setState(() => _installDeviceUpdates = value);
                        _edited();
                      },
                    ),
                    const HintText(
                      'The agent tells the person before a memory test (about 15 minutes, at their next restart). '
                      'Off by default: on an HP ProBook the test switched the PC off and recorded no result, so '
                      'the person had to turn it back on. Updates, a BIOS update included, are only what Windows Update itself offers the PC, never '
                      "a maker's tool, and take effect at the next restart. Kintsugi never restarts the PC for "
                      'either. Needs Windows agent 0.41.0 or later.',
                    ),
                    const SizedBox(height: 12),
                    const SubHeadingTight('Repairs if it keeps crashing'),
                    KintsugiCheckbox(
                      label: "Install HP's newest BIOS when Windows Update has none yet",
                      value: _installMakerBios,
                      onChanged: (value) {
                        setState(() => _installMakerBios = value);
                        _edited();
                      },
                    ),
                    const HintText(
                      "Off by default. When an HP PC's BIOS is behind HP's newest, Kintsugi downloads HP's BIOS package from HP, "
                      "checks it against HP's catalog, and the PC installs it with HP's own flasher, staged for the next restart "
                      'with BitLocker suspended for that one restart. No HP tool is installed. A release is used only once it is '
                      '14 days old. HP PCs only, and only one with no BIOS setup password. Needs Windows agent 0.65.0 or later.',
                    ),
                    KintsugiCheckbox(
                      label: "Repair Windows' system files and scan the disk",
                      value: _repairSystemFiles,
                      onChanged: (value) {
                        setState(() => _repairSystemFiles = value);
                        _edited();
                      },
                    ),
                    KintsugiCheckbox(
                      label: 'Reinstall Windows over itself, keeping apps and files',
                      value: _reinstallWindows,
                      onChanged: (value) {
                        setState(() => _reinstallWindows = value);
                        _edited();
                      },
                    ),
                    const HintText(
                      'Tried in order, one per investigation, each only when the PC is still crashing after the one before had '
                      'time to work. The system repair runs DISM and SFC on mains power, up to 75 minutes. The reinstall needs a '
                      'Windows ISO on the Clients screen, takes an hour or two and ends with the usual restart prompt. A repair '
                      'switched off is passed over. Never on a Windows Server. Needs Windows agent 0.64.0 or later.',
                    ),
                    const SizedBox(height: 16),
                    const SubHeadingTight('Slack'),
                    LabelledField(
                      label: 'Slack webhook',
                      hints: const [
                        HintText(
                          'A Slack incoming webhook. A Google Chat space webhook works too. It is a credential: '
                          'it is never sent back to this screen.',
                        ),
                      ],
                      child: KintsugiTextField(
                        controller: _webhook,
                        obscureText: true,
                        hintText: hasWebhook ? 'Saved — leave blank to keep the saved one' : 'https://hooks.slack.com/services/…',
                        errorText: state.settings.errorFor('SlackWebhookUrl'),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    Wrap(spacing: 8, runSpacing: 8, children: [
                      SecondaryButton(
                        label: 'Send test message',
                        busy: state.testing,
                        tooltip: hasWebhook ? 'Sends to the saved webhook.' : 'Save a Slack webhook first.',
                        onPressed: hasWebhook && !busy ? () => context.read<DeviceInvestigationCubit>().sendTest() : null,
                      ),
                      if (hasWebhook)
                        SecondaryButton(label: 'Remove webhook', onPressed: busy ? null : () => _save(clearSlackWebhook: true)),
                    ]),
                    if (state.testSent) ...[
                      const SizedBox(height: 8),
                      const AlertBox.success('Slack accepted the test message.'),
                    ],
                    if (state.testError != null) ...[
                      const SizedBox(height: 8),
                      AlertBox.error(state.testError!),
                    ],
                    const SizedBox(height: 16),
                    LabelledField(
                      label: 'Slack webhook for CVE alerts (optional)',
                      hints: const [
                        HintText(
                          'Where the alert goes when VulnCheck lists a new exploited CVE that may affect this fleet. A Slack webhook '
                          'belongs to one channel, so to choose or change the channel, save the webhook of that channel here. '
                          'Blank uses the webhook above. Never sent back to this screen.',
                        ),
                      ],
                      child: KintsugiTextField(
                        controller: _cveWebhook,
                        obscureText: true,
                        hintText: hasCveWebhook ? 'Saved — leave blank to keep the saved one' : 'Blank: use the webhook above',
                        errorText: state.settings.errorFor('CveAlertWebhookUrl'),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    Wrap(spacing: 8, runSpacing: 8, children: [
                      SecondaryButton(
                        label: 'Send test CVE alert',
                        busy: state.testing,
                        tooltip: hasCveWebhook || hasWebhook ? 'Sends to the CVE alert webhook, or the main one.' : 'Save a Slack webhook first.',
                        onPressed: (hasCveWebhook || hasWebhook) && !busy
                            ? () => context.read<DeviceInvestigationCubit>().sendTest(cve: true)
                            : null,
                      ),
                      if (hasCveWebhook)
                        SecondaryButton(
                          label: 'Use the main webhook',
                          onPressed: busy ? null : () => _save(clearCveAlertWebhook: true),
                        ),
                    ]),
                    const SizedBox(height: 16),
                    const SubHeadingTight('This server'),
                    LabelledField(
                      label: "This server's address",
                      hints: const [
                        HintText(
                          'Used to link the alert to the device report, so it must be the address an '
                          'administrator opens this screen on, and https. The investigation runs on a timer, '
                          'so it cannot be worked out from a request.',
                        ),
                      ],
                      child: KintsugiTextField(
                        controller: _consoleBaseUrl,
                        hintText: 'https://kintsugi.example.com',
                        errorText: state.settings.errorFor('ConsoleBaseUrl'),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                  ],
                ),
                aside: const SettingsAside(
                  title: 'What it does',
                  children: [
                    AlertBox.info('Off until an administrator turns it on.'),
                    SizedBox(height: 12),
                    HintText(
                      'Every 15 minutes Kintsugi looks for Unstable devices. For each one it asks the '
                      "device's agent for the last 7 days of operating-system warnings and errors, without "
                      "anyone asking. The log arrives at the device's next hourly check-in, and the request "
                      "is on the device's timeline as \"Kintsugi (automatic)\".",
                    ),
                    SizedBox(height: 12),
                    HintText(
                      'On a Windows PC the agent also checks the hardware itself: it decodes the fatal-error '
                      'records, reads whether each shutdown was on battery or the charger, the battery and disk '
                      "health, and compares the BIOS with the maker's newest (HP, Lenovo, Dell). Then it carries "
                      'out the fixes switched on here.',
                    ),
                    SizedBox(height: 12),
                    HintText(
                      'The configured AI then writes the likely cause and fix from the health events, '
                      "Kintsugi's own hypotheses and excerpts of the log, with the device's name and serial "
                      'number removed. This spends the AI budget. When the AI is not configured or fails, the '
                      "report comes from Kintsugi's rules instead, and says so.",
                    ),
                    SizedBox(height: 12),
                    HintText(
                      'The report is kept on the device report page and posted to the webhook with a link to '
                      'that page. A device is investigated once every 7 days at most, unless it logs a new '
                      'fatal hardware error, and never more than once a day.',
                    ),
                  ],
                ),
              ),
              const SizedBox(height: 24),
              Align(
                alignment: Alignment.centerLeft,
                child: PrimaryButton(label: 'Save', busy: state.settings.saving, onPressed: busy ? null : _save),
              ),
            ],
          );
        },
      );
}
