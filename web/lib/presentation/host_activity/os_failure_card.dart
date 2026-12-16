import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:intl/intl.dart';

import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/host_activity.dart';
import '../../domain/entities/patch_failure.dart';

final _codePattern = RegExp(r'0x[0-9a-fA-F]{8}');
final _kbPattern = RegExp(r'KB\d{6,7}', caseSensitive: false);

/// The error codes (`0x800F081F`) the agent's output names, each once, in order of first mention.
List<String> osFailureCodes(String text) => _unique(_codePattern.allMatches(text).map((m) => '0x${m[0]!.substring(2).toUpperCase()}'));

/// The updates (`KB5143579`) the agent's output names, each once, in order of first mention.
List<String> osFailureKbs(String text) => _unique(_kbPattern.allMatches(text).map((m) => m[0]!.toUpperCase()));

List<String> _unique(Iterable<String> values) => values.toSet().toList();

/// Where Windows keeps its own list of what it installed, for the person who wants to compare.
const windowsHistoryPath = 'Settings → Windows Update → Update history';

/// What opens when a failed operating system update is clicked on the timeline: why it failed and
/// what to do (the server's reading of the output), the codes and updates named, the host's build,
/// and the raw output. [failure] is the open failure for the same operating system, when there is one.
class OsFailureCard extends StatelessWidget {
  const OsFailureCard({super.key, required this.event, required this.failure, required this.data});

  final HostEvent event;
  final PatchFailure? failure;
  final HostActivity data;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final output = event.detail ?? failure?.details ?? '';
    final codes = osFailureCodes(output);
    final kbs = osFailureKbs(output);
    final stamp = DateFormat('yyyy-MM-dd HH:mm');
    final waiting = data.pendingUpdates.where((p) => p.isOperatingSystem).firstOrNull;

    Widget row(String label, String value) => Padding(
          padding: const EdgeInsets.only(bottom: 4),
          child: Row(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              SizedBox(width: 150, child: HintText(label)),
              Expanded(child: Text(value)),
            ],
          ),
        );

    return Container(
      key: const Key('os-failure-card'),
      margin: const EdgeInsets.only(top: 8),
      padding: const EdgeInsets.all(12),
      decoration: BoxDecoration(
        border: Border.all(color: palette.border),
        borderRadius: BorderRadius.circular(8),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          if (failure?.causeTitle != null) ...[
            Text(failure!.causeTitle!, style: const TextStyle(fontWeight: FontWeight.w600)),
            const SizedBox(height: 4),
            if (failure!.causeExplanation?.isNotEmpty ?? false) Text(failure!.causeExplanation!),
            if (failure!.suggestedFix?.isNotEmpty ?? false) ...[
              const SizedBox(height: 6),
              Text('What to do: ${failure!.suggestedFix!}'),
            ],
            const SizedBox(height: 10),
          ],
          if (data.operatingSystem != null) row('Operating system', data.operatingSystem!),
          if (waiting?.availableVersion != null) row('Update waiting', waiting!.availableVersion!),
          if (kbs.isNotEmpty) row('Updates named', kbs.join(', ')),
          if (codes.isNotEmpty) row('Error codes', codes.join(', ')),
          row('Tries', '${event.count} (last ${stamp.format(event.occurredUtc.toLocal())})'),
          if (failure != null) row('First failed', stamp.format(failure!.firstFailedUtc.toLocal())),
          if (failure != null && failure!.sameFailureCount > 1)
            row('Same failure', 'on ${failure!.sameFailureCount} devices'),
          if (data.isWindows) ...[
            const SizedBox(height: 4),
            const HintText('Windows keeps its own list of what it installed: Settings → Windows Update → Update history on the device. '
                'Kintsugi shows what it tried and what failed here; the Update history tab shows Windows’ own list once the PC has sent it.'),
          ],
          if (output.isNotEmpty) ...[
            const SizedBox(height: 10),
            Row(
              children: [
                const Expanded(child: HintText('What the host reported')),
                SecondaryButton(label: 'Copy', onPressed: () => Clipboard.setData(ClipboardData(text: output))),
              ],
            ),
            const SizedBox(height: 4),
            Text(output, style: AppTheme.mono(color: palette.amber, size: 12.8)),
          ],
        ],
      ),
    );
  }
}
