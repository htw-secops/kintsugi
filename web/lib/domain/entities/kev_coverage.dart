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
  ];
}
