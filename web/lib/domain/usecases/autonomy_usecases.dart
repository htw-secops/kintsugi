import '../entities/autonomy.dart';
import '../entities/fleet_coverage.dart';
import '../repositories/repositories.dart';

/// The Autonomy page's data for one period.
class GetAutonomy {
  const GetAutonomy(this._repository);

  final AutonomyRepository _repository;

  Future<Autonomy> call(AutonomyPeriod period, {String? month}) => _repository.get(period, month: month);
}

/// The current KEV device ranking for the Devices affected tab.
class GetMostExposedDevices {
  const GetMostExposedDevices(this._repository);

  final AutonomyRepository _repository;

  Future<MostExposedDevices> call({int take = 5}) => _repository.mostExposedDevices(take: take);
}

/// Devices with an exploited CVE open, per day, and how many are past the 48-hour target.
class GetKevBacklog {
  const GetKevBacklog(this._repository);

  final AutonomyRepository _repository;

  Future<KevBacklog> call({int days = 60}) => _repository.kevBacklog(days: days);
}

/// The outstanding exploited CVEs with their ages, for the report behind the KEV chart.
class GetExposureReport {
  const GetExposureReport(this._repository);

  final AutonomyRepository _repository;

  Future<ExposureReport> call() => _repository.exposureReport();
}

/// How many Windows PCs have the newest monthly update, and which do not.
class GetWindowsUpdateStatus {
  const GetWindowsUpdateStatus(this._repository);

  final AutonomyRepository _repository;

  Future<WindowsUpdateStatus> call() => _repository.windowsUpdates();
}

/// How many Macs, or Linux machines, are current on operating system updates, and which are not. [system] is `macos` or `linux`.
class GetSystemUpdateStatus {
  const GetSystemUpdateStatus(this._repository);

  final AutonomyRepository _repository;

  Future<SystemUpdateStatus> call(String system) => _repository.systemUpdates(system);
}

/// Records or clears who answers for an exploited CVE, by when, and what protects devices until then.
class SetCveTreatment {
  const SetCveTreatment(this._repository);

  final AutonomyRepository _repository;

  Future<void> call(String cveId, {required String owner, DateTime? targetDate, String? interimControl}) =>
      _repository.setCveTreatment(cveId, owner: owner, targetDate: targetDate, interimControl: interimControl);
}

class ClearCveTreatment {
  const ClearCveTreatment(this._repository);

  final AutonomyRepository _repository;

  Future<void> call(String cveId) => _repository.clearCveTreatment(cveId);
}

/// Which devices run an operating system its vendor no longer fixes.
class GetEndOfLifeReport {
  const GetEndOfLifeReport(this._repository);

  final AutonomyRepository _repository;

  Future<EndOfLifeReport> call() => _repository.endOfLifeReport();
}

/// A page of the devices held up by one cause, so a fleet of any size is read a page at a time.
class GetAutonomyCauseDevices {
  const GetAutonomyCauseDevices(this._repository);

  final AutonomyRepository _repository;

  Future<AutonomyDevicesPage> call(String key, {int skip = 0, int take = 25, String? search}) =>
      _repository.devices(key, skip: skip, take: take, search: search);
}

/// Patch now for every Windows device in one cause. The server resolves the devices, so the browser
/// sends only how many it was shown: a different count is refused.
class PatchAutonomyCause {
  const PatchAutonomyCause(this._repository);

  final AutonomyRepository _repository;

  Future<AutonomyPatchNowResult> call(String key, {required int expectedConnected, required bool includeOffline}) =>
      _repository.patchNow(key, expectedConnected: expectedConnected, includeOffline: includeOffline);
}

/// The Autonomy page's Coverage panel: CrowdStrike and Snipe-IT against Kintsugi (IP-1320).
class GetFleetCoverage {
  const GetFleetCoverage(this._repository);

  final AutonomyRepository _repository;

  Future<FleetCoverage> call() => _repository.coverage();
}
