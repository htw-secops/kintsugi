import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';

import '../../../core/di/locator.dart';
import '../../../core/network/api_exception.dart';
import '../../../core/router/app_router.dart';
import '../../../core/theme/kintsugi_palette.dart';
import '../../../core/widgets/alert_box.dart';
import '../../../core/widgets/buttons.dart';
import '../../../core/widgets/text_bits.dart';
import '../../../domain/entities/enums.dart';
import '../../../domain/entities/software_title.dart';
import '../../../domain/usecases/software_usecases.dart';

/// "Remove from every PC (Prohibited)": asks the server what prohibiting [applicationName] would do (IP-1265), shows it,
/// and once confirmed makes a Prohibited software title for the chosen OS, assigned to every end-user host there.
/// Completes with true when a title was made, so the caller knows to re-read.
///
/// Nothing the server decides is chosen here: the source, the package id and the counts come from the preview, and the
/// confirm sends the name and the OS only, so a package id cannot be planted from the browser. The dialog stays open
/// until the server accepts, and a refusal or a 409 is shown above the buttons rather than closing it.
Future<bool> showProhibitDialog(BuildContext context, {required String applicationName}) async =>
    await showDialog<bool>(
      context: context,
      builder: (_) => _ProhibitDialog(applicationName: applicationName),
    ) ??
    false;

class _ProhibitDialog extends StatefulWidget {
  const _ProhibitDialog({required this.applicationName});

  final String applicationName;

  @override
  State<_ProhibitDialog> createState() => _ProhibitDialogState();
}

class _ProhibitDialogState extends State<_ProhibitDialog> {
  ProhibitPreview? _preview;
  String? _os;
  String? _error;
  bool _saving = false;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load() async {
    try {
      final preview = await locator<GetProhibitPreview>()(widget.applicationName);
      if (!mounted) return;
      setState(() {
        _preview = preview;
        // The OS with the most hosts is the default; the first listed wins a tie, which is the server's own order.
        ProhibitOption? best;
        for (final option in preview.options) {
          if (best == null || option.hostCount > best.hostCount) best = option;
        }
        _os = best?.operatingSystem;
      });
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = _messageOf(error));
    }
  }

  static String _messageOf(ApiException error) =>
      error.validationErrors.isEmpty ? error.message : error.validationErrors.values.expand((m) => m).join(' ');

  ProhibitOption? get _option {
    final preview = _preview;
    if (preview == null) return null;
    for (final option in preview.options) {
      if (option.operatingSystem == _os) return option;
    }
    return null;
  }

  Future<void> _confirm(ProhibitOption option) async {
    setState(() {
      _saving = true;
      _error = null;
    });
    try {
      final overview = await locator<ProhibitApplication>()(widget.applicationName, option.operatingSystem);
      if (!mounted) return;
      // The prohibit worked either way; the note says the removal script's research did not start. The messenger is
      // read first, since the dialog's own context is gone once it closes.
      final messenger = ScaffoldMessenger.maybeOf(context);
      Navigator.of(context).pop(true);
      if (overview.researchNote case final note?) {
        messenger?.showSnackBar(SnackBar(content: Text(note), behavior: SnackBarBehavior.floating, width: 480));
      }
    } on ApiException catch (error) {
      if (mounted) {
        setState(() {
          _saving = false;
          _error = _messageOf(error);
        });
      }
    }
  }

  /// Closes the dialog, then goes to [path]: the router is read first, since the dialog's own context is gone after.
  void _go(String path) {
    final router = GoRouter.of(context);
    Navigator.of(context).pop(false);
    router.go(path);
  }

  static String _pcs(int count) => count == 1 ? '1 PC' : '$count PCs';

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final preview = _preview;
    final option = _option;
    final refused = preview?.refusal != null;

    return AlertDialog(
      backgroundColor: palette.surface,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(6),
        side: BorderSide(color: palette.border),
      ),
      title: Text('Remove from every PC', style: Theme.of(context).textTheme.titleLarge),
      content: SizedBox(
        width: 480,
        child: SingleChildScrollView(
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              HintText(widget.applicationName),
              const SizedBox(height: 12),
              if (preview == null && _error == null)
                const HintText('Loading…')
              else if (preview != null && refused)
                AlertBox.error(preview.refusal!)
              else if (preview != null && option != null) ...[
                if (preview.options.length > 1) ...[
                  RadioGroup<String>(
                    groupValue: _os,
                    onChanged: (value) {
                      if (!_saving && value != null) {
                        setState(() {
                          _os = value;
                          _error = null;
                        });
                      }
                    },
                    child: Column(
                      children: [
                        for (final o in preview.options)
                          RadioListTile<String>(
                            value: o.operatingSystem,
                            dense: true,
                            contentPadding: EdgeInsets.zero,
                            title: Text('${o.operatingSystem} (${_pcs(o.hostCount)})'),
                          ),
                      ],
                    ),
                  ),
                  const SizedBox(height: 8),
                ],
                ..._what(context, option),
              ],
              if (_error != null) ...[
                const SizedBox(height: 10),
                AlertBox.error(_error!),
              ],
            ],
          ),
        ),
      ),
      actions: [
        SecondaryButton(
          label: refused || preview == null && _error != null ? 'Close' : 'Cancel',
          onPressed: _saving ? null : () => Navigator.of(context).pop(false),
        ),
        if (!refused && option != null && option.existingTitleId == null)
          // The house style for a destructive confirm is a PrimaryButton named for the act, as Delete's is.
          PrimaryButton(label: 'Prohibit on ${option.operatingSystem}', busy: _saving, onPressed: () => _confirm(option)),
      ],
    );
  }

  List<Widget> _what(BuildContext context, ProhibitOption option) {
    final name = widget.applicationName;
    final how = option.viaPackageManager
        ? 'Removes $name with ${option.packageManager}\'s signed script (${option.packageId}) from ${_pcs(option.coveredHostCount)}.'
        : 'Removes $name with its own script from ${_pcs(option.coveredHostCount)}.';

    return [
      HintText(how),
      const SizedBox(height: 8),
      ..._scriptState(option),
      if (option.outsideHostCount > 0) ...[
        const SizedBox(height: 8),
        AlertBox.info(
          '${_pcs(option.outsideHostCount)} ${option.outsideHostCount == 1 ? 'has' : 'have'} it installed outside '
          '${option.packageManager}; this title won\'t remove ${option.outsideHostCount == 1 ? 'that one' : 'those'}. '
          'Add a Custom title on the Software screen for ${option.outsideHostCount == 1 ? 'it' : 'them'}.',
        ),
        const SizedBox(height: 4),
        LinkText(label: 'Open Software', onTap: () => _go(Routes.applicationsSoftware)),
      ],
      if (option.existingTitleId != null) ...[
        const SizedBox(height: 8),
        AlertBox.info('Already a ${option.operatingSystem} software title.'),
        const SizedBox(height: 4),
        LinkText(label: 'Open Software', onTap: () => _go(Routes.applicationsSoftware)),
      ],
    ];
  }

  List<Widget> _scriptState(ProhibitOption option) {
    final manager = option.viaPackageManager;
    final signWhere = manager ? 'Sign it on Upgrade Scripts.' : 'Sign it from this row\'s Review and sign.';
    final link = manager ? LinkText(label: 'Open Upgrade Scripts', onTap: () => _go(Routes.upgradeScripts)) : null;

    return switch (option.scriptState) {
      SoftwareScriptState.ready => [const HintText('Removal starts at each PC\'s next hourly check-in.')],
      SoftwareScriptState.unsigned => [
          HintText('Nothing is removed until the script is signed. $signWhere'),
          ?link,
        ],
      SoftwareScriptState.noActionMode => [
          const HintText('The signed script predates removal support; take and sign a new one on Upgrade Scripts.'),
          LinkText(label: 'Open Upgrade Scripts', onTap: () => _go(Routes.upgradeScripts)),
        ],
      // A custom title's research starts when this is confirmed (IP-1296). A package-manager title's never does: its
      // script is the manager's, so the old advice stands for it.
      SoftwareScriptState.missing => [
          HintText(manager
              ? 'There is no script yet; run Find Upgrade Paths first.'
              : 'Kintsugi drafts a removal script now; review and sign it on Software when it is ready.'),
        ],
      // A state this client does not know is not assumed to be ready.
      null => [const HintText('Nothing is removed until the script is ready.')],
    };
  }
}
