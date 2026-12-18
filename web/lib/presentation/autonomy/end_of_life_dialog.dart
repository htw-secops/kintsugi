import 'package:flutter/material.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/platform/page_navigator.dart';
import '../../domain/entities/autonomy.dart';
import '../../domain/usecases/autonomy_usecases.dart';

/// Where the CSV of the same report is served. A plain GET with the session cookie, answered as an attachment.
const endOfLifeCsvUrl = '/api/admin/autonomy/end-of-life-report.csv';

String _day(DateTime? d) => d == null ? 'none published' : DateFormat('d MMM yyyy').format(d);

/// Opens the operating system support report: which devices run a system its vendor no longer fixes, or soon will not.
Future<void> showEndOfLifeReport(BuildContext context) =>
    showDialog<void>(context: context, builder: (_) => const EndOfLifeDialog());

class EndOfLifeDialog extends StatefulWidget {
  const EndOfLifeDialog({super.key});

  @override
  State<EndOfLifeDialog> createState() => _EndOfLifeDialogState();
}

class _EndOfLifeDialogState extends State<EndOfLifeDialog> {
  late final Future<EndOfLifeReport> _report = locator<GetEndOfLifeReport>()();

  @override
  Widget build(BuildContext context) => AlertDialog(
        title: const Text('Operating system support'),
        content: SizedBox(
          width: 720,
          child: FutureBuilder<EndOfLifeReport>(
            future: _report,
            builder: (context, snapshot) {
              if (snapshot.hasError) return Text('The report could not be read: ${snapshot.error}', key: const Key('eol-error'));
              final report = snapshot.data;
              if (report == null) return const Padding(padding: EdgeInsets.all(24), child: Center(child: CircularProgressIndicator()));
              return EndOfLifeBody(report: report);
            },
          ),
        ),
        actions: [
          TextButton(
            key: const Key('eol-csv'),
            onPressed: () => locator<PageNavigator>().go(endOfLifeCsvUrl),
            child: const Text('Download CSV'),
          ),
          TextButton(onPressed: () => Navigator.of(context).pop(), child: const Text('Close')),
        ],
      );
}

class EndOfLifeBody extends StatelessWidget {
  const EndOfLifeBody({super.key, required this.report});

  final EndOfLifeReport report;

  static String statusText(String status) => switch (status) {
        'EndOfLife' => 'Support ended',
        'EndsSoon' => 'Ends soon',
        'Supported' => 'Supported',
        _ => 'Unknown',
      };

  @override
  Widget build(BuildContext context) {
    final bold = Theme.of(context).textTheme.titleSmall;
    final fetched = report.sourceFetchedUtc == null ? 'not read' : DateFormat('d MMM yyyy HH:mm').format(report.sourceFetchedUtc!.toLocal());
    return SingleChildScrollView(
      child: Column(crossAxisAlignment: CrossAxisAlignment.start, mainAxisSize: MainAxisSize.min, children: [
        Text('Devices checked: ${report.devicesChecked}. Support ended: ${report.devicesEndOfLife}. '
            'Ends within 90 days: ${report.devicesEndingSoon}. Unknown: ${report.devicesUnknown}.',
            key: const Key('eol-summary')),
        Text('End dates read from endoflife.date: $fetched', key: const Key('eol-fetched')),
        const SizedBox(height: 12),
        Text('By operating system', style: bold),
        if (report.rows.isEmpty) const Text('No devices.'),
        for (final r in report.rows)
          Padding(
            key: Key('eol-row-${r.operatingSystem}'),
            padding: const EdgeInsets.only(top: 6),
            child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
              Text('${r.operatingSystem} · ${r.devices} ${r.devices == 1 ? 'device' : 'devices'}', style: const TextStyle(fontWeight: FontWeight.w600)),
              Text('${statusText(r.status)}${r.status == 'Unknown' ? '' : ' · ends ${_day(r.endOfLife)}'}'),
              if (r.note != null) Text(r.note!),
            ]),
          ),
        const SizedBox(height: 12),
        Text(report.sourceNote),
      ]),
    );
  }
}
