import 'package:intl/intl.dart';

import '../../domain/entities/vulnerability.dart';

/// The plain-text answer to "are you affected by this CVE?", for pasting into an email to a vendor or a customer.
///
/// It says only what Kintsugi knows: which installed product versions the vulnerability database matched, how many
/// computers, and where each answer came from. It names no computer, person or address, and it never says "fixed"
/// or "not affected": a CVE that is not listed here is one Kintsugi found no match for, which is not proof.
String cveStatement(VulnerabilityFinding finding, {DateTime? now}) {
  final date = DateFormat('yyyy-MM-dd');
  final today = date.format((now ?? DateTime.now()).toUtc());
  final score = finding.cvssBaseScore == null
      ? 'not scored yet'
      : '${finding.cvssBaseScore!.toStringAsFixed(1)}${finding.cvssSeverity == null ? '' : ' (${finding.cvssSeverity})'}';

  final lines = <String>[
    '${finding.cveId}: our assessment as of $today',
    '',
    'Affected: yes. Our vulnerability scan matched ${finding.affectedSubjects.length} installed '
        'product version(s) on ${finding.hostCount} computer(s).',
    for (final subject in finding.affectedSubjects)
      '  - ${subject.displayName} ${subject.version} (${subject.hostCount} computer(s))',
    '',
    'Severity: CVSS $score${finding.cvssDerivedFromVector ? ', calculated from the published vector' : ''}.',
    if (finding.knownExploited)
      'CISA lists this vulnerability as actively exploited${finding.kevDateAddedUtc == null ? '' : ' (added ${date.format(finding.kevDateAddedUtc!.toUtc())})'}.',
    '',
    for (final kind in finding.affectedSubjects.map((s) => s.subjectKind).toSet()) '${kind.label}: ${kind.sourceLabel}',
    '',
    'How we matched it: by product name and version range. We did not test the computers themselves.',
    'This is a scan result, not a confirmed compromise. Details: ${finding.nvdUrl}',
  ];
  return lines.join('\n');
}
