import 'package:flutter/material.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/update_history.dart';
import '../../domain/usecases/host_activity_usecases.dart';

/// A Windows PC's own Windows Update history (Settings → Windows Update → Update history), as its agent last sent it.
///
/// Loads when the tab is opened, not with the rest of the page: most visits to a host never look at it.
class UpdateHistoryTab extends StatefulWidget {
  const UpdateHistoryTab({super.key, required this.hostId});

  final String hostId;

  @override
  State<UpdateHistoryTab> createState() => _UpdateHistoryTabState();
}

class _UpdateHistoryTabState extends State<UpdateHistoryTab> {
  UpdateHistory? _history;
  String? _error;
  bool _failedOnly = false;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load() async {
    try {
      final history = await locator<GetUpdateHistory>()(widget.hostId);
      if (mounted) setState(() => _history = history);
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    }
  }

  @override
  Widget build(BuildContext context) {
    if (_error != null) return AlertBox.error(_error!);
    final history = _history;
    if (history == null) return const EmptyPanel('Loading…');
    if (history.entries.isEmpty) {
      return const EmptyPanel('This PC has not sent its update history yet. The Windows agent sends it once a day.');
    }

    final stamp = DateFormat('yyyy-MM-dd HH:mm');
    final entries = _failedOnly
        ? history.entries.where((e) => e.isFailure).toList()
        : history.entries;

    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Row(
          children: [
            Expanded(
              child: HintText(
                'Windows Update’s own list for ${history.hostname}, read by the agent'
                '${history.lastReportedUtc == null ? '' : ' on ${stamp.format(history.lastReportedUtc!.toLocal())}'}. '
                'Up to the newest 100 entries.',
              ),
            ),
            SecondaryButton(
              key: const Key('update-history-filter'),
              label: _failedOnly ? 'Show all' : 'Failed only',
              onPressed: () => setState(() => _failedOnly = !_failedOnly),
            ),
          ],
        ),
        if (history.retrying) ...[
          const SizedBox(height: 12),
          _retryBanner(history, stamp),
        ],
        const SizedBox(height: 12),
        if (entries.isEmpty)
          const EmptyPanel('No failed entries in this list.')
        else
          KintsugiTable(
            minWidth: 960,
            columns: const [
              TableColumnSpec(label: 'When', width: FixedColumnWidth(150)),
              TableColumnSpec(label: 'Update'),
              TableColumnSpec(label: 'Action', width: FixedColumnWidth(110)),
              TableColumnSpec(label: 'Result', width: FixedColumnWidth(420)),
            ],
            rows: [
              for (final entry in entries)
                KintsugiTableRow(
                  cells: [
                    Text(stamp.format(entry.occurredUtc.toLocal())),
                    Text(entry.title),
                    Text(entry.isUninstall ? 'Uninstall' : 'Install'),
                    _result(entry),
                  ],
                ),
            ],
          ),
      ],
    );
  }

  /// What Kintsugi is doing about the open failure, in numbers a person can check on the timeline.
  Widget _retryBanner(UpdateHistory history, DateFormat stamp) {
    if (history.retryStopped) {
      return AlertBox.error(
        'Kintsugi tried ${history.retriesUsed} times and has stopped, so this PC needs a person. '
        'The failure stays open in Autonomy and on the Activity tab.',
      );
    }
    if (!history.autoRetry) {
      return const AlertBox.info(
        'Kintsugi does not retry this one: trying again cannot fix this cause (see What to do). '
        'It is open in Autonomy and on the Activity tab.',
      );
    }
    final next = history.nextRetryUtc;

    return AlertBox.info(
      'Kintsugi has tried ${history.retriesUsed} of ${history.maxRetries} times. '
      '${next != null && next.isAfter(DateTime.now()) ? 'The next try is after ${stamp.format(next.toLocal())}, when the PC next sends this list. ' : 'It tries again when the PC next sends this list (about once a day). '}'
      'It stops after ${history.maxRetries} tries and leaves the failure for a person.',
    );
  }

  Widget _result(UpdateHistoryEntry entry) {
    final chip = switch (entry.result) {
      UpdateHistoryResult.failed || UpdateHistoryResult.succeededWithErrors => StatusChip(entry.result.label, statusKey: 'patch-failed'),
      UpdateHistoryResult.succeeded => StatusChip(entry.result.label, statusKey: 'up-to-date'),
      _ => StatusChip.neutral(entry.result.label),
    };

    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        chip,
        if (entry.errorCode != null) HintText(entry.errorCode!),
        if (entry.finishedWithErrors)
          const HintText('Windows finished it with errors, so Kintsugi treats it as failed and retries it.'),
        if (entry.causeTitle != null) Text(entry.causeTitle!, style: const TextStyle(fontWeight: FontWeight.w600)),
        if (entry.explanation != null) HintText(entry.explanation!),
        if (entry.suggestedFix != null) HintText('What to do: ${entry.suggestedFix!}'),
      ],
    );
  }
}
