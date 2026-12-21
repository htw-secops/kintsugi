import 'package:flutter/material.dart';

import '../../core/theme/kintsugi_palette.dart';
import '../../domain/entities/kev_coverage.dart';

String kevDetections(int devices) => 'Open KEVs detected on $devices ${devices == 1 ? 'device' : 'devices'}.';

String kevCoverageLabel(KevCoverage? coverage) => switch (coverage?.partial) {
  null => 'KEV coverage unknown',
  true => 'Partial KEV coverage',
  false => 'Complete KEV coverage',
};

String noKevDetections(KevCoverage? coverage) => coverage?.partial == false
    ? 'No open KEVs detected on assessed devices.'
    : 'No open KEVs detected. ${kevCoverageLabel(coverage)}.';

/// The same scope accompanies the live backlog, the report and CVE Reporting.
/// Keep prior detections separate from both the device and current CVE counts.
class KevCoverageNotice extends StatelessWidget {
  const KevCoverageNotice({super.key, required this.coverage, this.onNavy = false, this.available = true});

  final KevCoverage? coverage;
  final bool onNavy;
  final bool available;

  @override
  Widget build(BuildContext context) {
    final c = coverage;
    final palette = context.palette;
    final amber = onNavy ? KintsugiPalette.dark.amber : palette.amber;
    final body = TextStyle(fontSize: onNavy ? 12 : 13, height: 1.4, color: onNavy ? palette.navMuted : palette.muted);
    final foreground = onNavy ? palette.onNav : palette.text;
    final title = body.copyWith(
      fontWeight: FontWeight.w700,
      color: available && c?.partial == false ? foreground : amber,
    );
    final status = available ? kevCoverageLabel(c) : 'KEV results unavailable. Waiting for a current assessment.';
    if (c == null) return Text(status, style: title);

    final gaps = [
      if (c.missingInventoryDevices > 0) '${c.missingInventoryDevices} missing inventory',
      if (c.staleDevices > 0) '${c.staleDevices} stale',
      if (c.pendingDevices > 0) '${c.pendingDevices} pending',
      if (c.failedDevices > 0) '${c.failedDevices} failed',
      if (c.unsupportedDevices > 0) '${c.unsupportedDevices} unsupported',
    ];
    String count(int n, String singular, [String? plural]) => '$n ${n == 1 ? singular : plural ?? '${singular}s'}';
    final devices = '${c.assessedDevices} of ${count(c.managedDevices, 'managed device')} had at least one check';
    final sources = [
      if (c.assessedApplicationsWithoutMapping > 0)
        '${count(c.assessedApplicationsWithoutMapping, 'app')} assessed without a saved mapping',
      if (c.applicationsWithoutRule > 0)
        '${count(c.applicationsWithoutRule, 'app')} had no matching rule in the KEV index',
      if (c.historyCheckedWindowsBuilds > 0)
        '${count(c.historyCheckedWindowsBuilds, 'Windows build')} checked using update history',
      if (c.observedPackages > 0)
        '${count(c.observedPackages, 'additional package')} checked individually from incomplete reports',
    ];
    final other = [
      if (c.unmappedTitles > 0) count(c.unmappedTitles, 'unmapped title'),
      if (c.suggestedTitles > 0)
        count(c.suggestedTitles, 'title with a suggested mapping', 'titles with suggested mappings'),
      if (c.uncertainFindings > 0) count(c.uncertainFindings, 'uncertain finding'),
      if (c.unresolvedAdvisories > 0) count(c.unresolvedAdvisories, 'unresolved advisory', 'unresolved advisories'),
    ];

    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      mainAxisSize: MainAxisSize.min,
      children: [
        Text(
          '$status${available ? ' · ' : ' '}$devices',
          semanticsLabel: '${available ? '$status.' : status} $devices.',
          style: title,
        ),
        if (c.heldFindings > 0)
          Text(
            '${count(c.heldFindings, 'previous detection')} held for verification, excluded from current counts.',
            style: body.copyWith(color: amber, fontWeight: FontWeight.w600),
          ),
        Text(
          'Installations assessed · Apps ${c.assessedApplications}/${c.applications} · '
          'Operating systems ${c.assessedOperatingSystems}/${c.operatingSystems} · '
          'Packages ${c.assessedPackages}/${c.packages}',
          semanticsLabel:
              'Installations assessed. '
              '${c.assessedApplications} of ${c.applications} applications, '
              '${c.assessedOperatingSystems} of ${c.operatingSystems} operating systems, '
              '${c.assessedPackages} of ${c.packages} packages.',
          style: body,
        ),
        if (sources.isNotEmpty) Text(sources.join(' · '), style: body),
        if (c.screenedApplications > 0)
          Text(
            'Automatic catalogue search covered ${c.screenedApplications} of ${c.applications} reported apps, '
            'including earlier inventory. ${c.unidentifiedApplications} still need product identification.',
            style: body,
          ),
        if (c.hasEarlierChecks)
          Text(
            'Earlier inventory checked separately · Apps ${c.lastKnownApplications} · '
            'Operating systems ${c.lastKnownOperatingSystems} · Packages ${c.lastKnownPackages}. '
            '${count(c.lastKnownOnlyDevices, 'device')} with earlier evidence only. '
            'These checks cannot confirm an open KEV or a fix.',
            style: body,
          ),
        if (gaps.isNotEmpty)
          Text(
            'Device gaps (may overlap) · ${gaps.join(' · ')}',
            semanticsLabel: 'Device gaps may overlap. ${gaps.join(', ')}.',
            style: body,
          ),
        if (other.isNotEmpty) Text(other.join(' · '), semanticsLabel: '${other.join(', ')}.', style: body),
      ],
    );
  }
}
