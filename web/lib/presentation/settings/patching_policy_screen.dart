import 'dart:typed_data';

import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/platform/file_picker.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/settings.dart';
import '../../domain/usecases/settings_usecases.dart';
import 'patching_policy_bloc.dart';
import 'settings_state.dart';

/// How often agents patch, how far a required restart can be deferred, and what the Windows agent's
/// end-user popups are branded with. What `Pages/Settings/PatchingPolicy.cshtml` was.
class PatchingPolicySettingsScreen extends StatelessWidget {
  const PatchingPolicySettingsScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => PatchingPolicyBloc(
          getSettings: locator<GetPatchingPolicySettings>(),
          updateSettings: locator<UpdatePatchingPolicySettings>(),
        )..add(const PatchingPolicyRequested()),
        child: const _PatchingPolicyForm(),
      );
}

class _PatchingPolicyForm extends StatefulWidget {
  const _PatchingPolicyForm();

  @override
  State<_PatchingPolicyForm> createState() => _PatchingPolicyFormState();
}

class _PatchingPolicyFormState extends State<_PatchingPolicyForm> {
  final _intervalValue = TextEditingController();
  final _delayValue = TextEditingController();
  final _maxDelayCount = TextEditingController();
  final _organisationName = TextEditingController();
  final _windowsTargetRelease = TextEditingController();
  final _cleanupFreeSpaceGb = TextEditingController();
  final _cleanupProfileDays = TextEditingController();
  final _cleanupDownloadsDays = TextEditingController();

  PatchingTimeUnit _intervalUnit = PatchingTimeUnit.days;
  PatchingTimeUnit _delayUnit = PatchingTimeUnit.days;
  bool _manageWindowsUpdate = false;
  WindowsDiskCleanup _cleanup = const WindowsDiskCleanup();

  // Held here rather than in the bloc, like the units above: it is form state until Save is pressed.
  Uint8List? _logo;

  /// Why the last file picked was refused. Cleared by a good pick, a removal or a reload.
  String? _logoError;

  @override
  void dispose() {
    _intervalValue.dispose();
    _delayValue.dispose();
    _maxDelayCount.dispose();
    _organisationName.dispose();
    _windowsTargetRelease.dispose();
    _cleanupFreeSpaceGb.dispose();
    _cleanupProfileDays.dispose();
    _cleanupDownloadsDays.dispose();
    super.dispose();
  }

  /// Fills the controls from whatever the server holds.
  ///
  /// Driven by a listener rather than by the builder, because a builder that assigned to a
  /// controller would fight the operator for the cursor on every rebuild — and rebuilds happen on
  /// every keystroke.
  void _hydrate(PatchingPolicySettings settings) {
    _intervalValue.text = settings.intervalValue.toString();
    _delayValue.text = settings.delayValue.toString();
    _maxDelayCount.text = settings.maxDelayCount.toString();
    _organisationName.text = settings.organisationName ?? '';
    _windowsTargetRelease.text = settings.windowsTargetRelease ?? '';
    _cleanupFreeSpaceGb.text = settings.windowsDiskCleanup.freeSpaceGb.toString();
    _cleanupProfileDays.text = settings.windowsDiskCleanup.profileDays.toString();
    _cleanupDownloadsDays.text = settings.windowsDiskCleanup.downloadsDays.toString();
    setState(() {
      _intervalUnit = settings.intervalUnit;
      _delayUnit = settings.delayUnit;
      _logo = settings.organisationLogoPng;
      _logoError = null;
      _manageWindowsUpdate = settings.manageWindowsUpdate;
      _cleanup = settings.windowsDiskCleanup;
    });
  }

  /// One of the clean-up's switches changed. Locked while saving, like every other control here.
  void _setCleanup(bool saving, WindowsDiskCleanup Function(WindowsDiskCleanup c) change) {
    if (saving) return;
    setState(() => _cleanup = change(_cleanup));
    context.read<PatchingPolicyBloc>().add(const PatchingPolicyEdited());
  }

  /// Opens the browser's file dialog. Nothing may be awaited before the call: the browser opens the
  /// dialog only inside the click's user activation (see [FilePicker.pick]).
  Future<void> _pickLogo() async {
    final bloc = context.read<PatchingPolicyBloc>();
    Uint8List? bytes;
    try {
      bytes = await locator<FilePicker>()
          .pick(accept: '.png,image/png', maxBytes: PatchingPolicySettings.maxOrganisationLogoBytes);
    } on FileTooLargeException {
      if (mounted) setState(() => _logoError = PatchingPolicySettings.logoTooLarge);
      return;
    } catch (_) {
      // A file removed or unreadable after it was chosen. Said under the field rather than left as
      // an uncaught error from a button press, which would show nothing at all.
      if (mounted) setState(() => _logoError = 'That file could not be read. Try choosing it again.');
      return;
    }
    if (bytes == null || !mounted) return;
    // Save can be pressed while a picked file is still being read, and the save's answer re-fills
    // the form (`_hydrate`), which would put the old logo back over this one. So the pick waits for
    // that answer and lands on top of it, as an edit still to be saved.
    if (bloc.state.saving) {
      await bloc.stream.firstWhere((state) => !state.saving, orElse: () => bloc.state);
      if (!mounted) return;
    }

    final problem = PatchingPolicySettings.logoProblem(bytes);
    setState(() {
      // A refused file leaves the current logo where it was, so a mistaken pick loses nothing.
      if (problem == null) _logo = bytes;
      _logoError = problem;
    });
    bloc.add(const PatchingPolicyEdited());
  }

  void _removeLogo() {
    setState(() {
      _logo = null;
      _logoError = null;
    });
    context.read<PatchingPolicyBloc>().add(const PatchingPolicyEdited());
  }

  void _save() {
    // A refused pick's message would otherwise outlive the save: the logo it refers to was never
    // kept, so an unchanged policy comes back equal and nothing else would clear it.
    setState(() => _logoError = null);
    context.read<PatchingPolicyBloc>().add(PatchingPolicySaveRequested(PatchingPolicySettings(
          // Parsed leniently on purpose: the server validates these, and rejecting a half-typed
          // number in the client would mean two sets of rules to keep in step. A blank field falls
          // back to the default the server itself would use.
          intervalValue: int.tryParse(_intervalValue.text) ?? 7,
          intervalUnit: _intervalUnit,
          delayValue: int.tryParse(_delayValue.text) ?? 1,
          delayUnit: _delayUnit,
          maxDelayCount: int.tryParse(_maxDelayCount.text) ?? 3,
          // Sent as typed: the server trims it and treats blank as none.
          organisationName: _organisationName.text,
          organisationLogoPng: _logo,
          // Sent as typed, like the name: the server trims it, upper-cases it and treats blank as off.
          windowsTargetRelease: _windowsTargetRelease.text,
          manageWindowsUpdate: _manageWindowsUpdate,
          // The numbers parsed leniently like the ones above; a blank one falls back to the server's default.
          windowsDiskCleanup: WindowsDiskCleanup(
            enabled: _cleanup.enabled,
            freeSpaceGb: int.tryParse(_cleanupFreeSpaceGb.text.trim()) ?? const WindowsDiskCleanup().freeSpaceGb,
            deleteProfiles: _cleanup.deleteProfiles,
            profileDays: int.tryParse(_cleanupProfileDays.text.trim()) ?? const WindowsDiskCleanup().profileDays,
            removeOrphanFolders: _cleanup.removeOrphanFolders,
            deleteOldDownloads: _cleanup.deleteOldDownloads,
            downloadsDays: int.tryParse(_cleanupDownloadsDays.text.trim()) ?? const WindowsDiskCleanup().downloadsDays,
          ),
        )));
  }

  @override
  Widget build(BuildContext context) =>
      BlocConsumer<PatchingPolicyBloc, SettingsState<PatchingPolicySettings>>(
        listenWhen: (previous, current) => previous.value != current.value && current.value != null,
        listener: (context, state) => _hydrate(state.value!),
        // Every control is locked while a save is in flight: its answer re-fills the form through
        // `_hydrate`, so a logo picked or a field typed in meanwhile would be silently replaced.
        builder: (context, state) => PageScaffold(
          title: 'Patching Policy',
          subtitle: 'How often the kintsugi-agent should check for and apply patches, and — when '
              'installing one needs an application restart or a host reboot — how long that can be '
              'deferred and how many times before it must go through regardless.',
          children: [
            if (state.error != null) AlertBox.error(state.error!),
            if (state.saved) const AlertBox.success('Patching policy saved.'),
            SettingsFormPanel(
              children: [
                LabelledField(
                  label: 'Patch every',
                  hints: const [HintText('How often the agent should check for and apply patches.')],
                  child: _ValueAndUnit(
                    controller: _intervalValue,
                    unit: _intervalUnit,
                    onUnitChanged: (unit) => setState(() => _intervalUnit = unit),
                    onEdited: () => context.read<PatchingPolicyBloc>().add(const PatchingPolicyEdited()),
                    enabled: !state.saving,
                    errorText: state.errorFor('IntervalValue'),
                  ),
                ),
                LabelledField(
                  label: 'Delay length',
                  hints: const [
                    HintText(
                      'How long a single deferral lasts, when a required restart or reboot is '
                      'postponed.',
                    ),
                  ],
                  child: _ValueAndUnit(
                    controller: _delayValue,
                    unit: _delayUnit,
                    onUnitChanged: (unit) => setState(() => _delayUnit = unit),
                    onEdited: () => context.read<PatchingPolicyBloc>().add(const PatchingPolicyEdited()),
                    enabled: !state.saving,
                    errorText: state.errorFor('DelayValue'),
                  ),
                ),
                LabelledField(
                  label: 'Maximum number of delays',
                  hints: const [
                    HintText(
                      'How many times a required restart or reboot can be postponed before the agent '
                      'must force it through. Zero means it can never be deferred.',
                    ),
                  ],
                  child: SizedBox(
                    width: 128,
                    child: KintsugiTextField(
                      controller: _maxDelayCount,
                      keyboardType: TextInputType.number,
                      enabled: !state.saving,
                      errorText: state.errorFor('MaxDelayCount'),
                      onChanged: (_) =>
                          context.read<PatchingPolicyBloc>().add(const PatchingPolicyEdited()),
                    ),
                  ),
                ),
                LabelledField(
                  label: 'Windows feature release',
                  hints: const [
                    HintText(
                      'The newest Windows release PCs are upgraded to, for example 26H2, using Windows Update\'s own '
                      'feature update. It installs in the background on mains power, and the restart policy finishes it. '
                      'Leave blank to upgrade no PCs.',
                    ),
                  ],
                  child: SizedBox(
                    width: 128,
                    child: KintsugiTextField(
                      controller: _windowsTargetRelease,
                      hintText: 'Off',
                      enabled: !state.saving,
                      errorText: state.errorFor('WindowsTargetRelease'),
                      onChanged: (_) =>
                          context.read<PatchingPolicyBloc>().add(const PatchingPolicyEdited()),
                    ),
                  ),
                ),
                KintsugiCheckbox(
                  key: const Key('patching-policy-manage-windows-update'),
                  label: 'Kintsugi manages Windows Update',
                  value: _manageWindowsUpdate,
                  onChanged: (value) {
                    // Locked while saving, like every other control here.
                    if (state.saving) return;
                    setState(() => _manageWindowsUpdate = value);
                    context.read<PatchingPolicyBloc>().add(const PatchingPolicyEdited());
                  },
                ),
                const HintText(
                  'Turns Windows\' own automatic updates off on every Windows PC, so only Kintsugi installs updates and '
                  'only the restart policy restarts. These are the settings an RMM uses when it manages OS patches itself, '
                  'so the two agree while both are installed. Turning this off puts back only what Kintsugi changed. '
                  'Never applied to Windows Server.',
                ),
                ..._diskCleanupSection(state),
                const SubHeadingTight('What users see'),
                const HintText('Windows PCs pick up changes at their next check-in.'),
                LabelledField(
                  label: 'Organisation name',
                  child: KintsugiTextField(
                    controller: _organisationName,
                    // A placeholder, not a real organisation: this repository is public.
                    hintText: 'Shown on every popup, e.g. Example Corp IT',
                    enabled: !state.saving,
                    errorText: state.errorFor('OrganisationName'),
                    onChanged: (_) =>
                        context.read<PatchingPolicyBloc>().add(const PatchingPolicyEdited()),
                  ),
                ),
                LabelledField(
                  label: 'Logo',
                  hints: const [
                    HintText(
                      'A PNG of up to ${PatchingPolicySettings.maxOrganisationLogoBytes ~/ 1024} KB, '
                      'shown beside the name.',
                    ),
                  ],
                  child: _LogoPicker(
                    logo: _logo,
                    error: _logoError ?? state.errorFor('OrganisationLogoPng'),
                    onChoose: state.saving ? null : _pickLogo,
                    onRemove: state.saving ? null : _removeLogo,
                  ),
                ),
                Align(
                  alignment: Alignment.centerLeft,
                  child: PrimaryButton(
                    label: 'Save Policy',
                    busy: state.saving,
                    onPressed: state.loading ? null : _save,
                  ),
                ),
              ],
            ),
          ],
        ),
      );

  /// Settings > Patching Policy's "Disk clean-up" section. It says plainly what is deleted, because it deletes people's
  /// profiles: the wording is the warning.
  List<Widget> _diskCleanupSection(SettingsState<PatchingPolicySettings> state) {
    void edited() => context.read<PatchingPolicyBloc>().add(const PatchingPolicyEdited());
    Widget number(TextEditingController controller, String errorKey, String key) => SizedBox(
          width: 96,
          child: KintsugiTextField(
            key: Key(key),
            controller: controller,
            keyboardType: TextInputType.number,
            enabled: !state.saving,
            errorText: state.errorFor(errorKey),
            onChanged: (_) => edited(),
          ),
        );

    return [
      const SubHeadingTight('Disk clean-up (Windows)'),
      KintsugiCheckbox(
        key: const Key('patching-policy-disk-cleanup-enabled'),
        label: 'Free up space automatically',
        value: _cleanup.enabled,
        onChanged: (value) => _setCleanup(state.saving, (c) => WindowsDiskCleanup(
              enabled: value,
              freeSpaceGb: c.freeSpaceGb,
              deleteProfiles: c.deleteProfiles,
              profileDays: c.profileDays,
              removeOrphanFolders: c.removeOrphanFolders,
              deleteOldDownloads: c.deleteOldDownloads,
              downloadsDays: c.downloadsDays,
            )),
      ),
      const HintText(
        'When a PC\'s system drive is below the free space set here or has 10% or less of its space free, or a Windows update '
        'needs more room, Kintsugi cleans it up, at most '
        'once a day: Windows Update\'s cache, temporary files, the recycle bin, crash dumps, old logs, Windows Installer '
        'packages no installed program uses, and leftover Windows installation files. With the boxes below ticked, it also '
        'deletes user profiles nobody has signed in to recently, with everything in them, and folders under C:\\Users that no '
        'profile owns. Members of the PC\'s Administrators group, built-in accounts, whoever is '
        'signed in and the newest profile are never deleted. Never on Windows Server, in maintenance, or while Windows is '
        'installing. "Free up space now" on a device\'s report runs it once with these settings, ticked or not.',
      ),
      LabelledField(
        label: 'Run when free space is below (GB)',
        child: number(_cleanupFreeSpaceGb, 'WindowsDiskCleanup.FreeSpaceGb', 'patching-policy-disk-cleanup-gb'),
      ),
      KintsugiCheckbox(
        key: const Key('patching-policy-disk-cleanup-profiles'),
        label: 'Delete user profiles nobody has signed in to for the days below',
        value: _cleanup.deleteProfiles,
        onChanged: (value) => _setCleanup(state.saving, (c) => WindowsDiskCleanup(
              enabled: c.enabled,
              freeSpaceGb: c.freeSpaceGb,
              deleteProfiles: value,
              profileDays: c.profileDays,
              removeOrphanFolders: c.removeOrphanFolders,
              deleteOldDownloads: c.deleteOldDownloads,
              downloadsDays: c.downloadsDays,
            )),
      ),
      LabelledField(
        label: 'Profile unused for (days)',
        hints: const [HintText('At least 7, so nobody away for a week loses their profile.')],
        child: number(_cleanupProfileDays, 'WindowsDiskCleanup.ProfileDays', 'patching-policy-disk-cleanup-profile-days'),
      ),
      KintsugiCheckbox(
        key: const Key('patching-policy-disk-cleanup-orphans'),
        label: 'Delete folders under C:\\Users that no profile owns',
        value: _cleanup.removeOrphanFolders,
        onChanged: (value) => _setCleanup(state.saving, (c) => WindowsDiskCleanup(
              enabled: c.enabled,
              freeSpaceGb: c.freeSpaceGb,
              deleteProfiles: c.deleteProfiles,
              profileDays: c.profileDays,
              removeOrphanFolders: value,
              deleteOldDownloads: c.deleteOldDownloads,
              downloadsDays: c.downloadsDays,
            )),
      ),
      KintsugiCheckbox(
        key: const Key('patching-policy-disk-cleanup-downloads'),
        label: 'Delete files left untouched in Downloads for the days below',
        value: _cleanup.deleteOldDownloads,
        onChanged: (value) => _setCleanup(state.saving, (c) => WindowsDiskCleanup(
              enabled: c.enabled,
              freeSpaceGb: c.freeSpaceGb,
              deleteProfiles: c.deleteProfiles,
              profileDays: c.profileDays,
              removeOrphanFolders: c.removeOrphanFolders,
              deleteOldDownloads: value,
              downloadsDays: c.downloadsDays,
            )),
      ),
      LabelledField(
        label: 'Downloads untouched for (days)',
        child: number(_cleanupDownloadsDays, 'WindowsDiskCleanup.DownloadsDays', 'patching-policy-disk-cleanup-downloads-days'),
      ),
      const HintText(
        'With this ticked, a clean-up that starts by itself first warns the person signed in that their Downloads folder will '
        'be emptied in the next hour, and to move anything they need somewhere safe. An hour after they answer the warning, '
        'everything in their Downloads is deleted, not only old files. If nobody can be warned (nobody signed in, more than '
        'one person signed in, or no Kintsugi icon running), or nobody answers the warning, only files untouched for the days '
        'above are deleted, as "Free up space now" always does.',
      ),
    ];
  }
}

/// A number beside its unit — `.value-unit-row`.
class _ValueAndUnit extends StatelessWidget {
  const _ValueAndUnit({
    required this.controller,
    required this.unit,
    required this.onUnitChanged,
    required this.onEdited,
    required this.enabled,
    this.errorText,
  });

  final TextEditingController controller;
  final PatchingTimeUnit unit;
  final ValueChanged<PatchingTimeUnit> onUnitChanged;
  final VoidCallback onEdited;
  final bool enabled;
  final String? errorText;

  @override
  Widget build(BuildContext context) => Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          SizedBox(
            width: 96,
            child: KintsugiTextField(
              controller: controller,
              keyboardType: TextInputType.number,
              enabled: enabled,
              errorText: errorText,
              onChanged: (_) => onEdited(),
            ),
          ),
          const SizedBox(width: 10),
          Expanded(
            child: KintsugiDropdown<PatchingTimeUnit>(
              value: unit,
              items: PatchingTimeUnit.values,
              labelOf: (value) => value.label,
              onChanged: enabled
                  ? (value) {
                      onUnitChanged(value);
                      onEdited();
                    }
                  : null,
            ),
          ),
        ],
      );
}

/// The current logo, if there is one, above the buttons that change it.
class _LogoPicker extends StatelessWidget {
  const _LogoPicker({
    required this.logo,
    required this.error,
    required this.onChoose,
    required this.onRemove,
  });

  final Uint8List? logo;
  final String? error;
  final VoidCallback? onChoose;
  final VoidCallback? onRemove;

  @override
  Widget build(BuildContext context) {
    final logo = this.logo;
    final error = this.error;

    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        if (logo != null)
          Padding(
            padding: const EdgeInsets.only(bottom: 10),
            child: Image.memory(
              logo,
              height: 48,
              fit: BoxFit.contain,
              // Passes the signature check but will not decode: say so rather than let the image
              // error reach the console, since the agent will not be able to draw it either.
              errorBuilder: (_, _, _) => const HintText('This PNG cannot be displayed.'),
            ),
          ),
        Wrap(
          spacing: 10,
          runSpacing: 10,
          children: [
            SecondaryButton(label: logo == null ? 'Choose PNG' : 'Replace', onPressed: onChoose),
            if (logo != null) SecondaryButton(label: 'Remove', onPressed: onRemove),
          ],
        ),
        if (error != null)
          Padding(
            padding: const EdgeInsets.only(top: 6),
            child: Text(
              error,
              style: Theme.of(context).textTheme.bodySmall?.copyWith(color: context.palette.red),
            ),
          ),
      ],
    );
  }
}
