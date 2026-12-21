import 'package:equatable/equatable.dart';

/// The server's assessment of managed devices. Device gaps may overlap.
/// Applications, operating systems and packages count installations, not titles.
class KevCoverage extends Equatable {
  const KevCoverage({
    required this.assessmentVersion,
    required this.partial,
    required this.managedDevices,
    required this.assessedDevices,
    required this.missingInventoryDevices,
    required this.staleDevices,
    required this.pendingDevices,
    required this.failedDevices,
    required this.unsupportedDevices,
    required this.applications,
    required this.assessedApplications,
    required this.operatingSystems,
    required this.assessedOperatingSystems,
    required this.packages,
    required this.assessedPackages,
    required this.unmappedTitles,
    required this.suggestedTitles,
    required this.heldFindings,
    required this.uncertainFindings,
    required this.unresolvedAdvisories,
    this.screenedApplications = 0,
    this.unidentifiedApplications = 0,
    this.assessedApplicationsWithoutMapping = 0,
    this.applicationsWithoutRule = 0,
    this.historyCheckedWindowsBuilds = 0,
    this.observedPackages = 0,
    this.lastKnownOnlyDevices = 0,
    this.lastKnownApplications = 0,
    this.lastKnownOperatingSystems = 0,
    this.lastKnownPackages = 0,
  });

  final String assessmentVersion;
  final bool partial;
  final int managedDevices;
  final int assessedDevices;
  final int missingInventoryDevices;
  final int staleDevices;
  final int pendingDevices;
  final int failedDevices;
  final int unsupportedDevices;
  final int applications;
  final int assessedApplications;
  final int operatingSystems;
  final int assessedOperatingSystems;
  final int packages;
  final int assessedPackages;
  final int unmappedTitles;
  final int suggestedTitles;

  /// Previous detections awaiting verification, outside the current list.
  final int heldFindings;
  final int uncertainFindings;
  final int unresolvedAdvisories;
  final int screenedApplications;
  final int unidentifiedApplications;
  final int assessedApplicationsWithoutMapping;
  final int applicationsWithoutRule;
  final int historyCheckedWindowsBuilds;
  final int observedPackages;
  final int lastKnownOnlyDevices;
  final int lastKnownApplications;
  final int lastKnownOperatingSystems;
  final int lastKnownPackages;

  bool get hasEarlierChecks => lastKnownApplications + lastKnownOperatingSystems + lastKnownPackages > 0;

  @override
  List<Object?> get props => [
    assessmentVersion,
    partial,
    managedDevices,
    assessedDevices,
    missingInventoryDevices,
    staleDevices,
    pendingDevices,
    failedDevices,
    unsupportedDevices,
    applications,
    assessedApplications,
    operatingSystems,
    assessedOperatingSystems,
    packages,
    assessedPackages,
    unmappedTitles,
    suggestedTitles,
    heldFindings,
    uncertainFindings,
    unresolvedAdvisories,
    screenedApplications,
    unidentifiedApplications,
    assessedApplicationsWithoutMapping,
    applicationsWithoutRule,
    historyCheckedWindowsBuilds,
    observedPackages,
    lastKnownOnlyDevices,
    lastKnownApplications,
    lastKnownOperatingSystems,
    lastKnownPackages,
  ];
}
