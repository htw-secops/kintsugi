import '../../core/network/json_reader.dart';
import '../../domain/entities/cve_remediation.dart';
import 'vulnerability_mapper.dart';

/// Reads a `CveRemediationDto`. An unknown status from a newer server reads as [RemediationStatus.noFixYet], the louder
/// one (a new reason is never shown as calmer than it is); an unknown basis reads as [ContainmentBasis.kintsugi].
CveRemediation cveRemediationFromJson(Map<String, dynamic> json) => CveRemediation(
      cveId: json['cveId'] as String? ?? '',
      automaticallyForced: json['automaticallyForced'] as bool? ?? false,
      forcedFromUtc: dateTimeFromJson(json['forcedFromUtc']),
      usesDetectionClock: json['usesDetectionClock'] == true,
      coverageIncomplete: json['coverageIncomplete'] == true,
      subjects: listFromJson(
        json['subjects'],
        (s) => SubjectRemediation(
          subjectKind: vulnerabilitySubjectKindFromJson(s['subjectKind']),
          displayName: s['displayName'] as String? ?? '',
          version: s['version'] as String? ?? '',
          statuses: listFromJson(
            s['statuses'],
            (c) => RemediationCount(
              status: _status(c['status']),
              hostCount: (c['hostCount'] as num?)?.toInt() ?? 0,
              owner: c['owner'] as String?,
              // Absent or null from a server older than the host list, or for a package count.
              hosts: listFromJson(
                c['hosts'],
                (h) => RemediationHost(
                  hostId: h['hostId'] as String? ?? '',
                  hostname: h['hostname'] as String? ?? '',
                  lastLoggedInUser: h['lastLoggedInUser'] as String?,
                  assignedShortName: h['assignedShortName'] as String?,
                  lastSeenUtc: dateTimeFromJson(h['lastSeenUtc']),
                  assetStatus: h['assetStatus'] as String?,
                ),
              ),
            ),
          ),
        ),
      ),
      patchNowHostCount: (json['patchNowHostCount'] as num?)?.toInt() ?? 0,
      needsContainment: json['needsContainment'] as bool? ?? false,
      steps: listFromJson(
        json['steps'],
        (s) => ContainmentStep(text: s['text'] as String? ?? '', basis: _basis(s['basis'])),
      ),
      references: listFromJson(
        json['references'],
        (r) => CveReference(url: r['url'] as String? ?? '', tags: stringListFromJson(r['tags'])),
      ),
      draft: switch (json['draft']) {
        final Map<String, dynamic> d => ContainmentDraft(
            steps: stringListFromJson(d['steps']),
            sources: stringListFromJson(d['sources']),
            draftedUtc: dateTimeRequiredFromJson(d['draftedUtc']),
            model: d['model'] as String?,
          ),
        _ => null,
      },
      draftExpected: json['draftExpected'] as bool? ?? false,
    );

/// The number of hosts a Patch now raised runs for.
int cvePatchNowRaisedFromJson(Object? json) => json is Map<String, dynamic> ? (json['raised'] as num?)?.toInt() ?? 0 : 0;

const _statusNames = [
  'PatchNowRaised',
  'PatchingOnSchedule',
  'DistributionUpdates',
  'Offline',
  'InMaintenance',
  'WaitingForSignature',
  'ScriptFailing',
  'NotResearched',
  'NoUpgradePath',
  'ManagedElsewhere',
  'PerUserInstall',
  'ServerWindow',
  'DiskFull',
  'NoFixYet',
  'ReviewFix',
];

RemediationStatus _status(Object? raw) =>
    enumFromJson(raw, RemediationStatus.values, _statusNames, RemediationStatus.noFixYet);

ContainmentBasis _basis(Object? raw) => enumFromJson(
      raw,
      ContainmentBasis.values,
      const ['Cisa', 'CvssVector', 'Kintsugi'],
      ContainmentBasis.kintsugi,
    );
