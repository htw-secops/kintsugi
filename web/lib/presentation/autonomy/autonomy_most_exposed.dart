import 'package:flutter/material.dart';
import 'package:intl/intl.dart';

import '../../core/router/app_router.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/autonomy.dart';
import '../../domain/entities/exposed_application.dart';

/// How many names each list shows. The rest are one click away on the page the names open.
const mostExposedShown = 5;

/// The Autonomy page's "Most exposed" card: the five applications and the five devices with the most open CVEs, each
/// with its number. A name opens, in a new tab, the screen where all of them are: CVE Reporting for an application,
/// the device's own report for a device. A list that has nothing to show says so instead of disappearing, so a quiet
/// fleet and a failed load do not look alike: a null list means the load failed and shows no list at all.
class MostExposedCard extends StatelessWidget {
  const MostExposedCard({super.key, required this.applications, required this.devices, required this.onOpen, this.kev});

  /// Worst first, as the server orders them. Null when they could not be loaded.
  final List<ExposedApplication>? applications;
  final List<ExposedDevice>? devices;

  /// The daily KEV record, for the "checked every day" line. Null when it could not be loaded: the line is left out.
  final KevBacklog? kev;

  /// Opens a route of this app in a new tab.
  final void Function(String route) onOpen;

  @override
  Widget build(BuildContext context) => KintsugiPanel(
        key: const Key('most-exposed'),
        child: SizedBox(
          width: double.infinity,
          child: Padding(
            padding: const EdgeInsets.all(16),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text('MOST EXPOSED', style: Theme.of(context).textTheme.titleMedium),
                const SizedBox(height: 4),
                const HintText('The applications and devices with the most open CVEs. Press a name to see all of them in a new tab.'),
                const SizedBox(height: 12),
                Wrap(
                  spacing: 32,
                  runSpacing: 16,
                  children: [
                    if (applications != null)
                      _Column(
                        title: 'Applications',
                        unit: 'CVEs',
                        empty: 'No application has an open CVE.',
                        rows: [
                          for (final a in applications!.take(mostExposedShown))
                            _Row(
                              name: a.applicationName,
                              count: a.cveCount,
                              exploited: a.knownExploited,
                              // CVE Reporting opens on the CVE to quote for this application: its exploited one first.
                              onTap: a.worstCveId == null ? null : () => onOpen(Routes.vulnerabilitiesFor(cve: a.worstCveId)),
                              // Where to see the versions installed and update them: Currently Installed, on this name.
                              onInstalled: () => onOpen(Routes.applicationsNamed(a.applicationName)),
                            ),
                        ],
                      ),
                    if (devices != null)
                      _Column(
                        title: 'Devices',
                        unit: 'exploited CVEs',
                        empty: 'No device has an exploited CVE open.',
                        rows: [
                          for (final d in devices!.take(mostExposedShown))
                            _Row(
                              name: d.hostname,
                              count: d.exploitedCveCount,
                              exploited: true,
                              onTap: () => onOpen(Routes.deviceReport(d.hostId)),
                            ),
                        ],
                      ),
                  ],
                ),
                if (kev?.today != null) ...[
                  const SizedBox(height: 12),
                  Text(dailyCheckLine(kev!), key: const Key('most-exposed-daily'), style: const TextStyle(fontSize: 12.5)),
                ],
              ],
            ),
          ),
        ),
      );
}

/// The daily line: the server records the KEV backlog once a day, so this says when it last did and whether the
/// number of devices with an exploited CVE open went up or down since the day before. With one record there is
/// nothing to compare yet, and it says so rather than "no change".
String dailyCheckLine(KevBacklog kev) {
  final point = kev.today;
  if (point == null) return 'Waiting for a current Kintsugi KEV assessment.';
  final today = point.devicesOpen;
  final last = kev.series.isEmpty ? null : kev.series.last;
  final base = 'Checked every day. ${DateFormat('yyyy-MM-dd').format(point.dateUtc)}: $today ${today == 1 ? 'device has' : 'devices have'} an exploited CVE open';
  if (last == null) return '$base. The change shows from tomorrow.';
  final change = today - last.devicesOpen;
  if (change == 0) return '$base, the same as ${DateFormat('yyyy-MM-dd').format(last.dateUtc)}.';
  return '$base, ${change > 0 ? '$change more' : '${-change} fewer'} than on ${DateFormat('yyyy-MM-dd').format(last.dateUtc)}.';
}

class _Row {
  const _Row({required this.name, required this.count, required this.exploited, required this.onTap, this.onInstalled});

  final String name;
  final int count;
  final bool exploited;
  final VoidCallback? onTap;
  final VoidCallback? onInstalled;
}

class _Column extends StatelessWidget {
  const _Column({required this.title, required this.unit, required this.empty, required this.rows});

  final String title;
  final String unit;
  final String empty;
  final List<_Row> rows;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    return SizedBox(
      width: 360,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Text(title, style: const TextStyle(fontWeight: FontWeight.w600)),
          const SizedBox(height: 6),
          if (rows.isEmpty) Text(empty),
          for (final r in rows)
            InkWell(
              key: Key('most-exposed-${r.name}'),
              onTap: r.onTap,
              child: Padding(
                padding: const EdgeInsets.symmetric(vertical: 6),
                child: Row(
                  children: [
                    Expanded(child: Text(r.name, overflow: TextOverflow.ellipsis)),
                    const SizedBox(width: 12),
                    // Red for a count that includes an exploited CVE: the ones somebody acts on this week.
                    Text('${r.count} $unit', style: TextStyle(fontWeight: FontWeight.w600, color: r.exploited ? palette.red : null)),
                    if (r.onInstalled != null)
                      TextButton(
                        key: Key('most-exposed-installed-${r.name}'),
                        onPressed: r.onInstalled,
                        child: const Text('Installed'),
                      ),
                  ],
                ),
              ),
            ),
        ],
      ),
    );
  }
}
