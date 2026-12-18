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
    );
    if (coverage.assessedDevices > coverage.managedDevices ||
        coverage.assessedApplications > coverage.applications ||
        coverage.assessedOperatingSystems > coverage.operatingSystems ||
        coverage.assessedPackages > coverage.packages) {
      return null;
    }
    return coverage;
  } on FormatException {
    return null;
  }
}
