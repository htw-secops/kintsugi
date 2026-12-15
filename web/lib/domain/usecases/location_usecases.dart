import '../entities/location.dart';
import '../repositories/repositories.dart';

class GetLocationSettings {
  const GetLocationSettings(this._repository);

  final LocationRepository _repository;

  Future<LocationSettings> call() => _repository.readSettings();
}

class UpdateLocationSettings {
  const UpdateLocationSettings(this._repository);

  final LocationRepository _repository;

  Future<LocationSettings> call(LocationSettings settings) => _repository.updateSettings(settings);
}

/// The newest reading per host, for the Locations map.
class GetLatestLocations {
  const GetLatestLocations(this._repository);

  final LocationRepository _repository;

  Future<List<LatestHostLocation>> call() => _repository.latest();
}

/// One host's readings in a span, oldest first.
class GetHostLocationHistory {
  const GetHostLocationHistory(this._repository);

  final LocationRepository _repository;

  Future<List<LocationReading>> call(String hostId, DateTime fromUtc, DateTime toUtc) =>
      _repository.history(hostId, fromUtc, toUtc);
}

class GetHostLocationSummary {
  const GetHostLocationSummary(this._repository);

  final LocationRepository _repository;

  Future<HostLocationSummary> call(String hostId) => _repository.summary(hostId);
}

class SetHostLocationOverride {
  const SetHostLocationOverride(this._repository);

  final LocationRepository _repository;

  Future<HostLocationSummary> call(String hostId, {bool? enabled, int? intervalMinutes}) =>
      _repository.setOverride(hostId, enabled: enabled, intervalMinutes: intervalMinutes);
}
