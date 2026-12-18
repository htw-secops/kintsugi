import 'package:kintsugi_web/data/models/kev_coverage_mapper.dart';

/// Device reasons overlap. Title counts differ from installation counts.
Map<String, dynamic> kevCoverageJson({bool partial = true, String version = 'assessment-v2'}) => {
  'assessmentVersion': version,
  'partial': partial,
  'managedDevices': 48,
  'assessedDevices': partial ? 44 : 48,
  'missingInventoryDevices': partial ? 1 : 0,
  'staleDevices': partial ? 2 : 0,
  'pendingDevices': partial ? 3 : 0,
  'failedDevices': partial ? 4 : 0,
  'unsupportedDevices': partial ? 1 : 0,
  'applications': 250,
  'assessedApplications': partial ? 180 : 250,
  'operatingSystems': 11,
  'assessedOperatingSystems': partial ? 9 : 11,
  'packages': 3000,
  'assessedPackages': partial ? 2650 : 3000,
  'unmappedTitles': partial ? 5 : 0,
  'suggestedTitles': partial ? 6 : 0,
  'heldFindings': partial ? 7 : 0,
  'uncertainFindings': partial ? 8 : 0,
  'unresolvedAdvisories': partial ? 9 : 0,
};

final partialCoverage = kevCoverageFromJson(kevCoverageJson())!;
final completeCoverage = kevCoverageFromJson(kevCoverageJson(partial: false))!;
final previousCoverage = kevCoverageFromJson(kevCoverageJson(partial: false, version: 'assessment-v1'))!;
