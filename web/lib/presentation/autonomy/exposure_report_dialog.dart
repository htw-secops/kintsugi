import 'package:flutter/material.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/platform/page_navigator.dart';
import '../../domain/entities/autonomy.dart';
import '../../domain/usecases/autonomy_usecases.dart';
import '../vulnerabilities/kev_coverage_notice.dart';
import 'cve_treatment_dialog.dart';

/// Where the CSV of the same report is served. A plain GET with the session cookie, answered as an attachment.
const exposureReportCsvUrl = '/api/admin/autonomy/v2/exposure-report.csv';

/// A target date is a calendar day, so it is shown as stored: `toLocal` would show the day before west of UTC.
String _calendarDay(DateTime d) => DateFormat('d MMM yyyy').format(d);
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
  late Future<ExposureReport> _report = locator<GetExposureReport>()();

  Future<void> _edit(ExposureRow row) async {
    final saved = await showDialog<bool>(
      context: context,
      builder: (_) => CveTreatmentDialog(
        row: row,
        onSave: (input) => locator<SetCveTreatment>()(row.cveId, owner: input.owner, targetDate: input.targetDate, interimControl: input.interimControl),
        onClear: () => locator<ClearCveTreatment>()(row.cveId),
      ),
    );
    if (saved == true && mounted) setState(() => _report = locator<GetExposureReport>()());
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
    title: const Text('KEV exposure report'),
    insetPadding: const EdgeInsets.symmetric(horizontal: 16, vertical: 24),
    content: SizedBox(
      width: 640,
      child: FutureBuilder<ExposureReport>(
        future: _report,
        builder: (context, snapshot) {
          if (snapshot.hasError) {
            return Text('KEV report unavailable. ${snapshot.error}', key: const Key('exposure-error'));
          }
          final report = snapshot.data;
          if (report == null) {
            return const Padding(
              padding: EdgeInsets.all(24),
              child: Center(child: CircularProgressIndicator()),
            );
          }
          return ExposureReportBody(report: report, onEdit: _edit);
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
  const ExposureReportBody({super.key, required this.report, this.onEdit});

  final ExposureReport report;

  /// Opens the form for one CVE. Null hides the Edit buttons.
  final void Function(ExposureRow row)? onEdit;

  /// The most CVEs listed here; the CSV holds all of them.
  static const maxListed = 50;

  @override
  Widget build(BuildContext context) {
    final bold = Theme.of(context).textTheme.titleSmall;
    final hasDetections = report.devicesOpen > 0;
    final detected = kevDetections(report.devicesOpen);
    final pairs = report.deviceCvePairs;
    final cves = report.cvesOpen;
    final listed = report.oldestListedUtc == null
        ? 'none'
        : '${_day(report.oldestListedUtc)} to ${_day(report.newestListedUtc)}';
    final seen = report.oldestFirstSeenUtc == null
        ? 'none recorded'
        : '${_day(report.oldestFirstSeenUtc)} to ${_day(report.newestFirstSeenUtc)}';
    return SingleChildScrollView(
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        mainAxisSize: MainAxisSize.min,
        children: [
          Text('As of ${_day(report.asOfUtc)}', style: Theme.of(context).textTheme.bodySmall),
          const SizedBox(height: 8),
          Text(
            hasDetections
                ? '$detected ${report.devicesPastTarget} past the 48-hour target. '
                      '$cves distinct ${cves == 1 ? 'CVE' : 'CVEs'} · $pairs device and CVE ${pairs == 1 ? 'pair' : 'pairs'}.'
                : detected,
            key: const Key('exposure-summary'),
          ),
          const SizedBox(height: 8),
          KevCoverageNotice(key: const Key('exposure-coverage'), coverage: report.coverage),
          if (hasDetections) ...[
            const SizedBox(height: 12),
            Text('Listed by CISA: $listed', key: const Key('exposure-listed')),
            Text('First seen by Kintsugi: $seen', key: const Key('exposure-seen')),
            const Text(
              'Overdue after 48 hours from the first open Kintsugi detection on each device. CISA dates are for reference.',
            ),
            if (report.ageBands.isNotEmpty) ...[
              const SizedBox(height: 12),
              Text('Time since Kintsugi detection (device and CVE pairs)', style: bold),
              for (final b in report.ageBands) Text('${b.label}: ${b.count}'),
            ],
            if (report.severityBands.isNotEmpty) ...[
              const SizedBox(height: 12),
              Text('By severity (CVEs)', style: bold),
              for (final b in report.severityBands) Text('${b.label}: ${b.count}'),
            ],
            const SizedBox(height: 12),
            Text('Who answers for each CVE', style: bold),
            Text(
              'Without an owner: ${report.cvesWithoutOwner}. Past their target date: ${report.cvesPastTarget}.',
              key: const Key('exposure-treatment-summary'),
            ),
            for (final row in report.rows.take(maxListed)) _CveRow(row: row, onEdit: onEdit),
            if (report.rows.length > maxListed)
              Text(
                'Showing $maxListed of ${report.rows.length} CVEs, most devices first. The CSV lists all of them.',
                key: const Key('exposure-more'),
              ),
          ],
          if (report.coverage?.partial != false) ...[
            const SizedBox(height: 12),
            const Text('A forecast needs complete KEV coverage.', key: Key('exposure-floor')),
          ] else if (hasDetections) ...[
            const SizedBox(height: 12),
            Text('When this may reach zero', style: bold),
            Text(
              report.zeroByUtc == null
                  ? 'No date. ${report.zeroByNote}'
                  : '${_day(report.zeroByUtc)}. ${report.zeroByNote}',
              key: const Key('exposure-zero'),
            ),
          ],
        ],
      ),
    );
  }
}

class _CveRow extends StatelessWidget {
  const _CveRow({required this.row, required this.onEdit});

  final ExposureRow row;
  final void Function(ExposureRow row)? onEdit;

  @override
  Widget build(BuildContext context) {
    final late = row.targetDate != null && row.targetDate!.isBefore(DateTime.now().toUtc().subtract(const Duration(days: 1)));
    return Padding(
      key: Key('cve-${row.cveId}'),
      padding: const EdgeInsets.only(top: 6),
      child: Row(crossAxisAlignment: CrossAxisAlignment.start, children: [
        Expanded(
          child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
            Text('${row.cveId} · ${row.severity} · ${row.devices} ${row.devices == 1 ? 'device' : 'devices'} · listed ${_day(row.listedUtc)}',
                style: const TextStyle(fontWeight: FontWeight.w600)),
            Text(row.owner == null ? 'No owner named' : 'Owner: ${row.owner}', key: Key('owner-${row.cveId}')),
            if (row.targetDate != null) Text('Fix by ${_calendarDay(row.targetDate!)}${late ? ' (past)' : ''}'),
            if (row.interimControl != null) Text('Until then: ${row.interimControl}'),
          ]),
        ),
        if (onEdit != null) TextButton(key: Key('edit-${row.cveId}'), onPressed: () => onEdit!(row), child: const Text('Edit')),
      ]),
    );
  }
}
