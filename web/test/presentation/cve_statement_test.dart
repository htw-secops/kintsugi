import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/vulnerability.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/cve_statement.dart';

VulnerabilityFinding _finding({bool exploited = false, double? score = 9.8}) => VulnerabilityFinding(
      cveId: 'CVE-2026-1111',
      description: null,
      cvssBaseScore: score,
      cvssSeverity: score == null ? null : 'CRITICAL',
      cvssVector: null,
      cvssVersion: '3.1',
      cvssDerivedFromVector: false,
      publishedUtc: null,
      knownExploited: exploited,
      kevDateAddedUtc: exploited ? DateTime.utc(2026, 10, 18) : null,
      kevDueDateUtc: null,
      kevKnownRansomwareUse: false,
      kevShortDescription: null,
      kevRequiredAction: null,
      hostCount: 14,
      affectedSubjects: const [
        AffectedSubject(
          cpeMappingId: 'm1',
          subjectKind: VulnerabilitySubjectKind.application,
          displayName: 'Adobe Acrobat (64-bit)',
          version: '25.001.21288',
          hostCount: 14,
        ),
      ],
      platforms: const ['Windows'],
    );

void main() {
  test('the statement names the product, version and counts, and where the answer came from', () {
    final text = cveStatement(_finding(exploited: true), now: DateTime.utc(2026, 12, 14));

    expect(text, contains('CVE-2026-1111: our assessment as of 2026-12-14'));
    expect(text, contains('1 installed product version(s) on 14 computer(s)'));
    expect(text, contains('Adobe Acrobat (64-bit) 25.001.21288 (14 computer(s))'));
    expect(text, contains('CVSS 9.8 (CRITICAL)'));
    expect(text, contains('actively exploited (added 2026-10-18)'));
    expect(text, contains('https://nvd.nist.gov/vuln/detail/CVE-2026-1111'));
    expect(text, contains('by product name and version range'));
  });

  test('an unscored, unlisted CVE says so and does not claim exploitation', () {
    final text = cveStatement(_finding(score: null), now: DateTime.utc(2026, 12, 14));

    expect(text, contains('not scored yet'));
    expect(text, isNot(contains('exploited')));
  });
}
