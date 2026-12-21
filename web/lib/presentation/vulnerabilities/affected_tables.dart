import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../../core/di/locator.dart';
import '../../core/platform/page_navigator.dart';
import '../../core/router/app_router.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/autonomy.dart';
import '../../domain/entities/exposed_application.dart';
import '../../domain/entities/kev_coverage.dart';
import 'kev_coverage_notice.dart';

String _route(ExposedApplication a) => switch (a.route) {
      ExposureRoute.managedElsewhere => 'Managed elsewhere: ${a.owner ?? 'owner not named'}',
      ExposureRoute.noUpgradePath => 'No owner, no update path found',
      ExposureRoute.kintsugiPatches => 'Kintsugi patches it',
      ExposureRoute.notResearched => 'Not researched yet',
    };

/// The applications as plain tab-separated text, to paste into an email or a ticket to a vendor.
String affectedApplicationsText(List<ExposedApplication> apps) => [
      'Application\tWorst CVE\tCVSS\tCVEs\tExploited\tDevices',
      for (final a in apps)
        '${a.applicationName}\t${a.worstCveId ?? ''}\t${a.worstCvssScore?.toStringAsFixed(1) ?? ''}\t${a.cveCount}\t${a.knownExploited ? 'yes' : 'no'}\t${a.hostCount}',
    ].join('\n');

/// The devices as plain tab-separated text.
String affectedDevicesText(List<ExposedDevice> devices) => [
      'Device\tExploited CVEs',
      for (final d in devices) '${d.hostname}\t${d.exploitedCveCount}',
    ].join('\n');

/// The toolbar above both tables: what the list is, its total, and a button that copies it.
class _Toolbar extends StatelessWidget {
  const _Toolbar({required this.hint, required this.text, required this.what});

  final String hint;
  final String text;
  final String what;

  @override
  Widget build(BuildContext context) => Row(
        children: [
          Expanded(child: HintText(hint)),
          SecondaryButton(
            key: Key('copy-$what'),
            label: 'Copy list',
            onPressed: () async {
              await Clipboard.setData(ClipboardData(text: text));
              if (context.mounted) {
                ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text('Copied the $what list.')));
              }
            },
          ),
        ],
      );
}

/// Every application with an open CVE, with the number to quote to its vendor.
class AffectedApplicationsTable extends StatelessWidget {
  const AffectedApplicationsTable({super.key, required this.applications});

  final List<ExposedApplication> applications;

  @override
  Widget build(BuildContext context) {
    if (applications.isEmpty) {
      return const EmptyPanel('No application has an open CVE. Only applications with a confirmed CPE mapping are checked, so one missing here may not be mapped yet. See CVE Mapping.');
    }
    return KintsugiTable(
      minWidth: 900,
      toolbar: _Toolbar(
        what: 'applications',
        hint: 'Every application with an open CVE, worst first. Press a CVE to see it in CVE Reporting.',
        text: affectedApplicationsText(applications),
      ),
      columns: const [
        TableColumnSpec(label: 'Application', width: FlexColumnWidth(2)),
        TableColumnSpec(label: 'Worst CVE', width: FlexColumnWidth(1.4)),
        TableColumnSpec(label: 'CVEs', alignRight: true, width: FixedColumnWidth(80)),
        TableColumnSpec(label: 'Exploited', width: FixedColumnWidth(110)),
        TableColumnSpec(label: 'Devices', alignRight: true, width: FixedColumnWidth(90)),
        TableColumnSpec(label: 'Who fixes it', width: FlexColumnWidth(2)),
      ],
      rows: [
        for (final a in applications)
          KintsugiTableRow(
            key: ValueKey('affected-app-${a.applicationName}'),
            cells: [
              Text(a.applicationName, style: const TextStyle(fontWeight: FontWeight.w600)),
              a.worstCveId == null
                  ? const Text('')
                  : InkWell(
                      onTap: () => locator<PageNavigator>().openAppRouteInNewTab(Routes.vulnerabilitiesFor(cve: a.worstCveId)),
                      child: Text(a.worstCveId!, style: const TextStyle(decoration: TextDecoration.underline)),
                    ),
              Text('${a.cveCount}'),
              a.knownExploited ? const StatusChip('Exploited', statusKey: 'cve-critical') : const Text('No'),
              Text('${a.hostCount}'),
              Text(_route(a)),
            ],
          ),
      ],
    );
  }
}

/// Every device with an exploited CVE open, with how many.
class AffectedDevicesTable extends StatelessWidget {
  const AffectedDevicesTable({super.key, required this.devices, required this.total, this.coverage});

  final List<ExposedDevice> devices;
  final KevCoverage? coverage;

  /// How many devices have an exploited CVE open. More than [devices] holds when the server cut the list.
  final int total;

  @override
  Widget build(BuildContext context) {
    if (devices.isEmpty) return EmptyPanel(noKevDetections(coverage));
    return KintsugiTable(
      minWidth: 500,
      toolbar: _Toolbar(
        what: 'devices',
        hint: total > devices.length
            ? 'The first ${devices.length} of $total devices with open KEVs detected, worst first. Copy list holds these ${devices.length}. Press a name to open its report.'
            : 'Devices with open KEVs detected, worst first. Press a name to open its report.',
        text: affectedDevicesText(devices),
      ),
      columns: const [
        TableColumnSpec(label: 'Device', width: FlexColumnWidth(3)),
        TableColumnSpec(label: 'Exploited CVEs', alignRight: true, width: FixedColumnWidth(150)),
      ],
      rows: [
        for (final d in devices)
          KintsugiTableRow(
            key: ValueKey('affected-device-${d.hostId}'),
            cells: [
              InkWell(
                onTap: () => locator<PageNavigator>().openAppRouteInNewTab(Routes.deviceReport(d.hostId)),
                child: Text(d.hostname, style: const TextStyle(decoration: TextDecoration.underline)),
              ),
              Text('${d.exploitedCveCount}'),
            ],
          ),
      ],
    );
  }
}
