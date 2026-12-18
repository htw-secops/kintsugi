import 'package:flutter/material.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/platform/page_navigator.dart';
import '../../domain/entities/autonomy.dart';
import '../../domain/usecases/autonomy_usecases.dart';

/// Where the CSV of the same report is served. A plain GET with the session cookie, answered as an attachment.
const exposureReportCsvUrl = '/api/admin/autonomy/v2/exposure-report.csv';

String _day(DateTime? d) => d == null ? 'unknown' : DateFormat('d MMM yyyy').format(d.toLocal());

/// Opens the exposure report: the exploited CVEs still open, how old they are and when they may reach zero.
Future<void> showExposureReport(BuildContext context) =>
    showDialog<void>(context: context, builder: (_) => const ExposureReportDialog());

class ExposureReportDialog extends StatefulWidget {
  const ExposureReportDialog({super.key});

  @override
  State<ExposureReportDialog> createState() => _ExposureReportDialogState();
}

class _ExposureReportDialogState extends State<ExposureReportDialog> {
  late final Future<ExposureReport> _report = locator<GetExposureReport>()();

  @override
  Widget build(BuildContext context) => AlertDialog(
        title: const Text('Outstanding exploited vulnerabilities'),
        content: SizedBox(
          width: 640,
          child: FutureBuilder<ExposureReport>(
            future: _report,
            builder: (context, snapshot) {
              if (snapshot.hasError) return Text('The report could not be read: ${snapshot.error}', key: const Key('exposure-error'));
              final report = snapshot.data;
              if (report == null) return const Padding(padding: EdgeInsets.all(24), child: Center(child: CircularProgressIndicator()));
              return ExposureReportBody(report: report);
            },
          ),
        ),
        actions: [
          TextButton(
            key: const Key('exposure-csv'),
            onPressed: () => locator<PageNavigator>().go(exposureReportCsvUrl),
            child: const Text('Download CSV'),
          ),
          TextButton(onPressed: () => Navigator.of(context).pop(), child: const Text('Close')),
        ],
      );
}

class ExposureReportBody extends StatelessWidget {
  const ExposureReportBody({super.key, required this.report});

  final ExposureReport report;

  @override
  Widget build(BuildContext context) {
    final bold = Theme.of(context).textTheme.titleSmall;
    final listed = report.oldestListedUtc == null ? 'none' : '${_day(report.oldestListedUtc)} to ${_day(report.newestListedUtc)}';
    final seen = report.oldestFirstSeenUtc == null ? 'none recorded' : '${_day(report.oldestFirstSeenUtc)} to ${_day(report.newestFirstSeenUtc)}';
    return SingleChildScrollView(
      child: Column(crossAxisAlignment: CrossAxisAlignment.start, mainAxisSize: MainAxisSize.min, children: [
        Text('As of ${_day(report.asOfUtc)}', style: Theme.of(context).textTheme.bodySmall),
        const SizedBox(height: 8),
        Text('Devices with an exploited CVE open: ${report.devicesOpen} (${report.devicesPastTarget} past the 48-hour target). '
            'Different CVEs: ${report.cvesOpen}. Device-and-CVE pairs: ${report.deviceCvePairs}.',
            key: const Key('exposure-summary')),
        const SizedBox(height: 8),
        Text('Listed by CISA: $listed', key: const Key('exposure-listed')),
        Text('First seen by Kintsugi: $seen', key: const Key('exposure-seen')),
        const Text('Overdue after 48 hours from the first open Kintsugi detection on each device. CISA dates are for reference.'),
        const SizedBox(height: 12),
        Text('Time since Kintsugi detection (device and CVE pairs)', style: bold),
        for (final b in report.ageBands) Text('${b.label}: ${b.count}'),
        const SizedBox(height: 12),
        Text('By severity (CVEs)', style: bold),
        for (final b in report.severityBands) Text('${b.label}: ${b.count}'),
        const SizedBox(height: 12),
        Text('When this may reach zero', style: bold),
        Text(report.zeroByUtc == null ? 'No date. ${report.zeroByNote}' : '${_day(report.zeroByUtc)}. ${report.zeroByNote}', key: const Key('exposure-zero')),
        const SizedBox(height: 12),
        const Text('Coverage includes mapped applications and operating systems, plus supported Linux packages. '
            'Unmapped software and network devices can leave gaps in these counts.', key: Key('exposure-floor')),
      ]),
    );
  }
}
