import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/data/models/kev_coverage_mapper.dart';
import 'package:kintsugi_web/data/models/vulnerability_mapper.dart';

import '../support/kev_coverage.dart';

void main() {
  test('current, individual and earlier checks have disjoint totals', () {
    final raw = {
      ...kevCoverageJson(),
      'assessmentVersion': 'native-advisories-v3',
      'historyCheckedWindowsBuilds': 3,
      'screenedApplications': 250,
      'unidentifiedApplications': 0,
      'assessedApplicationsWithoutMapping': 91,
      'applicationsWithoutRule': 110,
      'lastKnownOnlyDevices': 4,
      'lastKnownApplications': 70,
      'lastKnownOperatingSystems': 2,
      'observedPackages': 150,
      'lastKnownPackages': 200,
    };
    final result = kevCoverageFromJson(raw)!;
    expect(result.hasEarlierChecks, isTrue);
    expect((result.screenedApplications, result.assessedApplicationsWithoutMapping), (250, 91));
    expect((result.assessedDevices, result.lastKnownOnlyDevices), (44, 4));
    expect((result.historyCheckedWindowsBuilds, result.lastKnownOperatingSystems), (3, 2));
    expect((result.applicationsWithoutRule, result.lastKnownApplications), (110, 70));
    expect((result.observedPackages, result.lastKnownPackages), (150, 200));
    expect(kevCoverageFromJson({...raw}..remove('lastKnownPackages')), isNull);
    for (final invalid in [
      {'lastKnownOnlyDevices': 5},
      {'lastKnownApplications': 1, 'lastKnownOperatingSystems': 0, 'lastKnownPackages': 0},
      {'applicationsWithoutRule': 181},
      {'screenedApplications': 251},
      {'unidentifiedApplications': 1},
      {'assessedApplicationsWithoutMapping': 181},
      {'historyCheckedWindowsBuilds': 10},
      {'lastKnownApplications': 71},
      {'observedPackages': 151},
      {'lastKnownPackages': -1},
      {'lastKnownOperatingSystems': 3},
      {'partial': false},
    ]) {
      expect(kevCoverageFromJson({...raw, ...invalid}), isNull);
    }
  });

  test('reads device gaps, assessed installations, titles and findings separately', () {
    final c = kevCoverageFromJson(kevCoverageJson())!;
    expect(c.assessmentVersion, 'assessment-v2');
    expect(c.partial, isTrue);
    expect((c.assessedDevices, c.managedDevices), (44, 48));
    expect(
      (c.missingInventoryDevices, c.staleDevices, c.pendingDevices, c.failedDevices, c.unsupportedDevices),
      (1, 2, 3, 4, 1),
    );
    expect((c.assessedApplications, c.applications), (180, 250));
    expect((c.assessedOperatingSystems, c.operatingSystems), (9, 11));
    expect((c.assessedPackages, c.packages), (2650, 3000));
    expect((c.unmappedTitles, c.suggestedTitles), (5, 6));
    expect((c.heldFindings, c.uncertainFindings, c.unresolvedAdvisories), (7, 8, 9));
    expect(c, partialCoverage);
    expect(c, isNot(kevCoverageFromJson(kevCoverageJson()..['heldFindings'] = 6)));
    expect(completeCoverage, isNot(previousCoverage));
  });

  test('missing or malformed coverage cannot certify a complete assessment', () {
    for (final raw in [
      null,
      false,
      <String, dynamic>{},
      kevCoverageJson(partial: false)..remove('partial'),
      kevCoverageJson(partial: false)..remove('heldFindings'),
      kevCoverageJson(partial: false)..['partial'] = 'false',
      kevCoverageJson(partial: false)..['assessmentVersion'] = ' ',
      kevCoverageJson(partial: false)..['assessedDevices'] = 49,
      kevCoverageJson(partial: false)..['failedDevices'] = -1,
    ]) {
      expect(kevCoverageFromJson(raw), isNull);
    }
  });

  test('the live backlog, historical points and report retain their own coverage', () {
    final point = {
      'dateUtc': '2026-12-17T00:00:00Z',
      'devicesOpen': 0,
      'withinTarget': 0,
      'overdue': 0,
      'dueWithin24Hours': 0,
      'coverage': kevCoverageJson(),
    };
    final response = {
      'basis': 'kintsugi-detection-48h-v1',
      'syncedAtUtc': '2026-12-17T00:00:00Z',
      'validUntilUtc': '2026-12-17T00:15:00Z',
      'coverage': kevCoverageJson(),
      'today': point,
      'series': [
        {...point, 'dateUtc': '2026-12-16T00:00:00Z', 'coverage': kevCoverageJson(partial: false)},
      ],
      'topDevices': [],
    };
    final reading = kevBacklogFromJson(response);
    expect(reading.coverage, partialCoverage);
    expect(reading.today!.coverage, partialCoverage);
    expect(reading.series.single.coverage, completeCoverage);
    expect(reading.topDevices, isEmpty);
    expect(reading.trendPoints, isEmpty);
    expect(reading, isNot(kevBacklogFromJson({...response, 'coverage': null})));
    expect(
      reading,
      isNot(
        kevBacklogFromJson({
          ...response,
          'today': {...point, 'coverage': null},
        }),
      ),
    );
    expect(kevBacklogFromJson({...response, 'coverage': null}).currentCoverage, partialCoverage);
    expect(kevBacklogFromJson({...response, 'today': null}).coverage, partialCoverage);

    final report = {
      'basis': 'kintsugi-detection-48h-v1',
      'asOfUtc': '2026-12-17T00:00:00Z',
      'devicesOpen': 0,
      'devicesPastTarget': 0,
      'cvesOpen': 0,
      'deviceCvePairs': 0,
      'coverage': kevCoverageJson(),
    };
    expect(exposureReportFromJson(report).coverage, partialCoverage);
    expect(exposureReportFromJson(report), isNot(exposureReportFromJson({...report, 'coverage': null})));
  });

  test('overview availability and coverage are independent and both participate in equality', () {
    final legacy = vulnerabilityOverviewFromJson({});
    expect(legacy.kevAvailable, isTrue);
    expect(legacy.coverage, isNull);
    final current = vulnerabilityOverviewFromJson({'coverage': kevCoverageJson(), 'kevAvailable': true});
    expect(current.coverage, partialCoverage);
    expect(current.kevAvailable, isTrue);
    expect(current, isNot(legacy));
    final waiting = vulnerabilityOverviewFromJson({'coverage': kevCoverageJson(), 'kevAvailable': false});
    expect(waiting.kevAvailable, isFalse);
    expect(waiting, isNot(current));
  });
}
