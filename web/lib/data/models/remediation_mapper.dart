import '../../domain/entities/remediation.dart';

/// Reads a `RemediationDto`.
RemediationBoard remediationFromJson(Map<String, dynamic> j) => (
    devicesValidUntilUtc: DateTime.tryParse(j['devicesValidUntilUtc'] as String? ?? '')?.toUtc(),
    lastCheckedUtc: DateTime.tryParse(j['lastCheckedUtc'] as String? ?? '')?.toUtc(),
    nextCheckUtc: DateTime.tryParse(j['nextCheckUtc'] as String? ?? '')?.toUtc(),
    tasks: [
      for (final t in (j['tasks'] as List<dynamic>? ?? const []))
        RemediationTask(
          key: (t as Map<String, dynamic>)['key'] as String? ?? '',
          group: t['group'] as String? ?? 'later',
          kind: t['kind'] as String? ?? 'cve',
          title: t['title'] as String? ?? '',
          why: t['why'] as String? ?? '',
          affects: t['affects'] as String? ?? '',
          fix: t['fix'] as String? ?? '',
          fixKind: t['fixKind'] as String? ?? '',
          status: t['status'] as String? ?? 'open',
          owner: t['owner'] as String?,
          startedUtc: DateTime.tryParse(t['startedUtc'] as String? ?? ''),
          doneUtc: DateTime.tryParse(t['doneUtc'] as String? ?? ''),
          reopened: t['reopened'] as bool? ?? false,
          target: t['target'] as String?,
          // An unknown word reads as "person": the louder answer, so nothing is quietly left to wait.
          needs: switch (t['needs']) { 'automatic' => 'automatic', 'done' => 'done', _ => 'person' },
          closedByCheck: t['closedByCheck'] as bool? ?? false,
        ),
    ],
  );
