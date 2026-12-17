import 'package:flutter/material.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/update_history.dart';
import '../../domain/usecases/host_activity_usecases.dart';

/// What opens when a "Patched Windows" line is clicked on the timeline: the updates Windows says it installed
/// since the PC's previous "Patched Windows" line. The timeline line itself carries no update names, so this
/// reads them from the host's Update history (the same list as that tab), and says so when the PC has not sent any.
class PatchedWindowsCard extends StatefulWidget {
  const PatchedWindowsCard({super.key, required this.hostId, required this.patchedUtc, this.sinceUtc});

  final String hostId;

  /// When Kintsugi recorded "Patched Windows".
  final DateTime patchedUtc;

  /// When the previous "Patched Windows" line was recorded; null for the oldest one (two days back is used).
  final DateTime? sinceUtc;

  @override
  State<PatchedWindowsCard> createState() => _PatchedWindowsCardState();
}

class _PatchedWindowsCardState extends State<PatchedWindowsCard> {
  List<UpdateHistoryEntry>? _entries;
  String? _error;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load() async {
    try {
      final history = await locator<GetUpdateHistory>()(widget.hostId);
      // Windows logs the install a little before the agent reports it, so the end is later than the line by a margin.
      final from = widget.sinceUtc ?? widget.patchedUtc.subtract(const Duration(days: 2));
      final to = widget.patchedUtc.add(const Duration(minutes: 30));
      final matching = [
        for (final e in history.entries)
          if (e.result == UpdateHistoryResult.succeeded &&
              !e.isUninstall &&
              e.occurredUtc.isAfter(from) &&
              !e.occurredUtc.isAfter(to))
            e,
      ];
      if (mounted) setState(() => _entries = matching);
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    }
  }

  @override
  Widget build(BuildContext context) {
    final entries = _entries;
    final stamp = DateFormat('yyyy-MM-dd HH:mm');
    return Padding(
      key: const Key('patched-windows-card'),
      padding: const EdgeInsets.only(top: 6),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          if (_error != null)
            HintText(_error!)
          else if (entries == null)
            const HintText('Loading…')
          else if (entries.isEmpty)
            const HintText(
              'No update names were recorded for this one. Only updates the PC sent in its Update history show here, '
              'and only the newest 100.',
            )
          else ...[
            const HintText('Updates Windows installed:'),
            for (final e in entries)
              Padding(
                padding: const EdgeInsets.only(top: 2),
                child: Text('${e.title}  ·  ${stamp.format(e.occurredUtc.toLocal())}'),
              ),
          ],
        ],
      ),
    );
  }
}
