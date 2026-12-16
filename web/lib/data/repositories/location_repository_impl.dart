import '../../core/network/api_client.dart';
import '../../core/network/json_reader.dart';
import '../../domain/entities/location.dart';
import '../../domain/repositories/repositories.dart';
import '../models/location_mapper.dart';

class LocationRepositoryImpl implements LocationRepository {
  const LocationRepositoryImpl(this._api);

  final ApiClient _api;

  @override
  Future<LocationSettings> readSettings() async =>
      locationSettingsFromJson(await _api.getJson('/api/admin/settings/location') as Map<String, dynamic>);

  @override
  Future<LocationSettings> updateSettings(LocationSettings settings) async => locationSettingsFromJson(
        await _api.putJson('/api/admin/settings/location', body: locationSettingsToJson(settings)) as Map<String, dynamic>,
      );

  @override
  Future<List<LatestHostLocation>> latest() async =>
      listFromJson(await _api.getJson('/api/admin/locations/latest'), latestHostLocationFromJson);

  @override
  Future<List<LocationReading>> history(String hostId, DateTime fromUtc, DateTime toUtc) async => listFromJson(
        await _api.getJson(
          '/api/admin/hosts/${Uri.encodeComponent(hostId)}/locations',
          query: {'fromUtc': fromUtc.toUtc().toIso8601String(), 'toUtc': toUtc.toUtc().toIso8601String()},
        ),
        locationReadingFromJson,
      );

  @override
  Future<HostLocationSummary> summary(String hostId) async => hostLocationSummaryFromJson(
        await _api.getJson('/api/admin/hosts/${Uri.encodeComponent(hostId)}/location') as Map<String, dynamic>,
      );

  @override
  Future<HostLocationSummary> setOverride(String hostId, {bool? enabled, int? intervalMinutes}) async =>
      hostLocationSummaryFromJson(
        await _api.putJson(
          '/api/admin/hosts/${Uri.encodeComponent(hostId)}/location-override',
          body: locationOverrideToJson(enabled: enabled, intervalMinutes: intervalMinutes),
        ) as Map<String, dynamic>,
      );
}
