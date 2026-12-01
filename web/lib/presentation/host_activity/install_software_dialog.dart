import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/software_title.dart';
import '../../domain/usecases/software_usecases.dart';

/// The host page's "Install software": the Required and Self-service titles for this host's operating
/// system, and an Install for each. Completes with the name of the title sent, or null when nothing was.
///
/// Install is a forced run for this host alone (`InstallSoftwareTitleOnHostCommand`), so it reaches a title the
/// host is not assigned and a Self-service one alike, and changes no assignment. Titles are added and assigned
/// on the Software screen; this dialog only installs one that already exists.
Future<String?> showInstallSoftwareDialog(BuildContext context, {required String hostId, required String hostname}) =>
    showDialog<String>(
      context: context,
      builder: (_) => _InstallSoftwareDialog(hostId: hostId, hostname: hostname),
    );

class _InstallSoftwareDialog extends StatefulWidget {
  const _InstallSoftwareDialog({required this.hostId, required this.hostname});

  final String hostId;
  final String hostname;

  @override
  State<_InstallSoftwareDialog> createState() => _InstallSoftwareDialogState();
}

class _InstallSoftwareDialogState extends State<_InstallSoftwareDialog> {
  List<HostSoftwareTitle>? _titles;
  String? _error;

  /// The title being sent, so only its button spins and the others wait.
  String? _sending;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load() async {
    try {
      final titles = await locator<GetHostSoftware>()(widget.hostId);
      if (mounted) setState(() => _titles = titles);
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = 'Could not load the software for this host: ${error.message}');
    }
  }

  Future<void> _install(HostSoftwareTitle title) async {
    setState(() {
      _sending = title.id;
      _error = null;
    });
    try {
      final result = await locator<InstallSoftwareOnHost>()(title.id, widget.hostId);
      if (!mounted) return;
      if (result.requested == 0) {
        // The forced-run handler refuses a host in maintenance or being removed by not counting it.
        setState(() => _error = '${widget.hostname} did not take the request. It may be in maintenance or being removed.');
      } else if (ModalRoute.of(context)?.isCurrent ?? false) {
        // Closed while the request was out, the dialog is still mounted for its exit animation, and a pop now
        // would take the page beneath it. The install was accepted either way.
        Navigator.of(context).pop(title.name);
      }
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    } finally {
      if (mounted) setState(() => _sending = null);
    }
  }

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final titles = _titles;

    return AlertDialog(
      backgroundColor: palette.surface,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(6),
        side: BorderSide(color: palette.border),
      ),
      title: Text('Install software on ${widget.hostname}', style: Theme.of(context).textTheme.titleLarge),
      content: SizedBox(
        width: 560,
        child: SingleChildScrollView(
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              const AlertBox.info(
                'Installs silently, with no prompt, even for a Self-service title. The host picks it up within a '
                'minute when it is online. An offline host keeps the request for 24 hours. If the install fails, '
                'the host tries again at each hourly check-in for those 24 hours. The title\'s assignment is not '
                'changed.',
              ),
              const SizedBox(height: 12),
              if (titles == null && _error == null)
                const HintText('Loading…')
              else if (titles != null && titles.isEmpty)
                const HintText(
                  'There is no Required or Self-service title for this host\'s operating system. Add one on the '
                  'Software screen.',
                )
              else if (titles != null)
                for (final title in titles) _row(title),
              if (_error != null) ...[
                const SizedBox(height: 10),
                AlertBox.error(_error!),
              ],
            ],
          ),
        ),
      ),
      actions: [
        SecondaryButton(label: 'Close', onPressed: () => Navigator.of(context).pop()),
      ],
    );
  }

  Widget _row(HostSoftwareTitle title) {
    final state = title.state;
    final script = title.scriptState;
    final why = script != SoftwareScriptState.ready
        ? 'Script ${script?.label.toLowerCase() ?? 'unknown'}: sign it on the Software screen first.'
        : state == HostSoftwareState.notApplicable
            ? 'This host does not have ${title.packageManager}.'
            : null;

    return Padding(
      key: Key('install-row-${title.id}'),
      padding: const EdgeInsets.symmetric(vertical: 6),
      child: Row(
        children: [
          Expanded(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text(title.name),
                HintText([
                  title.mode?.label ?? 'Unknown mode',
                  title.packageManager ?? 'Custom',
                  if (!title.assigned) 'not assigned to this host',
                  ?why,
                ].join(' · ')),
              ],
            ),
          ),
          const SizedBox(width: 10),
          StatusChip(state?.label ?? 'Unknown', statusKey: state?.statusKey ?? 'unknown'),
          const SizedBox(width: 10),
          SecondaryButton(
            key: Key('install-${title.id}'),
            label: state == HostSoftwareState.failed ? 'Retry' : 'Install',
            busy: _sending == title.id,
            onPressed: title.canInstall && _sending == null ? () => _install(title) : null,
          ),
        ],
      ),
    );
  }
}
