import '../../domain/entities/kev_coverage.dart';

/// Older servers omit coverage. A malformed reading is also unknown, so a
/// missing field can never turn into a reassuring zero or a complete trend.
KevCoverage? kevCoverageFromJson(Object? raw) {
  if (raw is! Map<String, dynamic>) return null;
  final version = raw['assessmentVersion'];
  final partial = raw['partial'];
  if (version is! String || version.trim().isEmpty || partial is! bool) return null;

  int count(String key) {
    final value = raw[key];
    if (value is! int || value < 0) throw FormatException(key);
    return value;
  }

  // Earlier generations did not break down how the inventory was checked.
  // Suppress those details on old payloads and reject inconsistent new ones.
  final automatic = version == 'native-advisories-v3';
  int detail(String key) => automatic || raw.containsKey(key) ? count(key) : 0;

  try {
    final coverage = KevCoverage(
      assessmentVersion: version,
      partial: partial,
      managedDevices: count('managedDevices'),
      assessedDevices: count('assessedDevices'),
      missingInventoryDevices: count('missingInventoryDevices'),
      staleDevices: count('staleDevices'),
      pendingDevices: count('pendingDevices'),
      failedDevices: count('failedDevices'),
      unsupportedDevices: count('unsupportedDevices'),
      applications: count('applications'),
      assessedApplications: count('assessedApplications'),
      operatingSystems: count('operatingSystems'),
      assessedOperatingSystems: count('assessedOperatingSystems'),
      packages: count('packages'),
      assessedPackages: count('assessedPackages'),
      unmappedTitles: count('unmappedTitles'),
      suggestedTitles: count('suggestedTitles'),
      heldFindings: count('heldFindings'),
      uncertainFindings: count('uncertainFindings'),
      unresolvedAdvisories: count('unresolvedAdvisories'),
      screenedApplications: detail('screenedApplications'),
      unidentifiedApplications: detail('unidentifiedApplications'),
      assessedApplicationsWithoutMapping: detail('assessedApplicationsWithoutMapping'),
      applicationsWithoutRule: detail('applicationsWithoutRule'),
      historyCheckedWindowsBuilds: detail('historyCheckedWindowsBuilds'),
      observedPackages: detail('observedPackages'),
      lastKnownOnlyDevices: detail('lastKnownOnlyDevices'),
      lastKnownApplications: detail('lastKnownApplications'),
      lastKnownOperatingSystems: detail('lastKnownOperatingSystems'),
      lastKnownPackages: detail('lastKnownPackages'),
    );
    if (coverage.assessedDevices + coverage.lastKnownOnlyDevices > coverage.managedDevices ||
        coverage.screenedApplications > coverage.applications ||
        coverage.assessedApplicationsWithoutMapping > coverage.assessedApplications ||
        coverage.assessedApplications + coverage.lastKnownApplications + coverage.unidentifiedApplications >
            coverage.applications ||
        coverage.assessedOperatingSystems + coverage.lastKnownOperatingSystems > coverage.operatingSystems ||
        coverage.assessedPackages + coverage.observedPackages + coverage.lastKnownPackages > coverage.packages ||
        coverage.applicationsWithoutRule > coverage.assessedApplications ||
        coverage.historyCheckedWindowsBuilds > coverage.assessedOperatingSystems ||
        coverage.lastKnownOnlyDevices >
            coverage.lastKnownApplications + coverage.lastKnownOperatingSystems + coverage.lastKnownPackages ||
        (!partial &&
            ((automatic && coverage.screenedApplications != coverage.applications) ||
                coverage.hasEarlierChecks ||
                coverage.historyCheckedWindowsBuilds + coverage.observedPackages + coverage.unidentifiedApplications >
                    0))) {
      return null;
    }
    return coverage;
  } on FormatException {
    return null;
  }
}
