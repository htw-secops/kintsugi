import 'package:flutter/material.dart';

import '../../core/widgets/text_bits.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/vulnerability.dart';

/// What a finding means for this fleet, in plain words, from facts the row already carries.
///
/// It adds nothing Kintsugi does not know. In particular it does not name a fixed version: the finding
/// holds none, so the text says to check the advisory rather than guess one.
class FindingWords {
  const FindingWords({required this.affected, required this.what, required this.why, required this.whatToDo});

  /// "Affected: yes, 2 hosts". Every finding here matched an installed version, so this is always a yes.
  final String affected;

  /// What the thing is, one line per kind of subject.
  final List<String> what;

  /// The installed version and which database said it is affected.
  final List<String> why;

  final String whatToDo;
}

String _hosts(int count) => count == 1 ? '1 host' : '$count hosts';

FindingWords findingInWords(VulnerabilityFinding finding) {
  final subjects = finding.affectedSubjects;
  final kinds = subjects.map((s) => s.subjectKind).toSet();

  final what = <String>[
    for (final kind in kinds)
      switch (kind) {
        VulnerabilitySubjectKind.operatingSystemPackage =>
          'A Linux package, named the way the distribution names its source package. It is often a library, not '
              'a program anyone opens.',
        VulnerabilitySubjectKind.operatingSystem => 'The operating system itself.',
        VulnerabilitySubjectKind.application => 'An installed application.',
      },
  ];

  final why = <String>[
    for (final subject in subjects.take(5))
      '${subject.displayName} ${subject.version} is installed on ${_hosts(subject.hostCount)}.',
    if (subjects.length > 5) 'and ${subjects.length - 5} more versions.',
    for (final kind in kinds) kind.sourceLabel,
  ];

  final String whatToDo;
  if (finding.knownExploited) {
    whatToDo = 'Patch first. CISA lists this as exploited in the wild. Install the vendor or distribution update.';
  } else if (kinds.contains(VulnerabilitySubjectKind.operatingSystemPackage)) {
    whatToDo = 'Install the distribution update for this package. If nothing uses it, remove it. Kintsugi does not '
        'show the fixed version, so check the distribution advisory.';
  } else if (kinds.contains(VulnerabilitySubjectKind.operatingSystem)) {
    whatToDo = 'Install the operating system update.';
  } else {
    whatToDo = 'Update the application. If the installed version is already newer than the one the CVE names, use '
        'Not Affected below and say why.';
  }

  return FindingWords(
    affected: 'Affected: yes, ${_hosts(finding.hostCount)}',
    what: what,
    why: why,
    whatToDo: whatToDo,
  );
}

/// The block at the top of a finding's detail: what it is, why it is affected, what to do.
class FindingInWords extends StatelessWidget {
  const FindingInWords({super.key, required this.finding});

  final VulnerabilityFinding finding;

  @override
  Widget build(BuildContext context) {
    final words = findingInWords(finding);
    final heading = Theme.of(context).textTheme.titleSmall;

    return Column(
      key: const Key('finding-in-words'),
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Text(words.affected, style: heading),
        const SizedBox(height: 6),
        for (final line in words.what) HintText(line),
        const SizedBox(height: 6),
        for (final line in words.why) Text(line),
        const SizedBox(height: 6),
        Text('What to do: ${words.whatToDo}'),
        const SizedBox(height: 12),
      ],
    );
  }
}
