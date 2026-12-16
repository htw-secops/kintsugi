import '../../core/network/json_reader.dart';
import '../../domain/entities/location.dart';

// The device-location DTOs (IP-1218), mirrored by hand from Kintsugi.Application/Location/LocationDtos.cs. Every enum is a
// camelCase string on the wire, never an ordinal.

LocationSettings locationSettingsFromJson(Map<String, dynamic> json) => LocationSettings(
      enabled: json['enabled'] as bool? ?? false,
      intervalMinutes: (json['intervalMinutes'] as num?)?.toInt() ?? 60,
      retentionDays: (json['retentionDays'] as num?)?.toInt() ?? 30,
    );

Map<String, Object?> locationSettingsToJson(LocationSettings settings) => {
      'enabled': settings.enabled,
      'intervalMinutes': settings.intervalMinutes,
      'retentionDays': settings.retentionDays,
    };

HostLocationPolicy locationPolicyFromJson(Map<String, dynamic> json) => HostLocationPolicy(
      enabled: json['enabled'] as bool? ?? false,
      intervalMinutes: (json['intervalMinutes'] as num?)?.toInt() ?? 60,
    );

LocationReading locationReadingFromJson(Map<String, dynamic> json) => LocationReading(
      capturedUtc: dateTimeRequiredFromJson(json['capturedUtc']),
      latitude: (json['latitude'] as num?)?.toDouble() ?? 0,
      longitude: (json['longitude'] as num?)?.toDouble() ?? 0,
      accuracyMetres: (json['accuracyMetres'] as num?)?.toDouble() ?? 0,
      source: json['source'] as String? ?? 'unknown',
      trigger: json['trigger'] as String? ?? 'timer',
    );

LatestHostLocation latestHostLocationFromJson(Map<String, dynamic> json) => LatestHostLocation(
      hostId: json['hostId'] as String? ?? '',
      hostName: json['hostName'] as String? ?? '',
      person: json['person'] as String?,
      // The pin's reading fields sit beside the host's own in one flat object.
      reading: locationReadingFromJson(json),
      status: LocationStatus.parse(json['status']),
      statusDetail: json['statusDetail'] as String?,
      statusUtc: dateTimeFromJson(json['statusUtc']),
    );

HostLocationSummary hostLocationSummaryFromJson(Map<String, dynamic> json) => HostLocationSummary(
      enabledOverride: json['enabledOverride'] as bool?,
      intervalMinutesOverride: (json['intervalMinutesOverride'] as num?)?.toInt(),
      effective: locationPolicyFromJson((json['effective'] as Map<String, dynamic>?) ?? const {}),
      status: LocationStatus.parse(json['status']),
      statusDetail: json['statusDetail'] as String?,
      statusUtc: dateTimeFromJson(json['statusUtc']),
      lastReading: json['lastReading'] is Map<String, dynamic>
          ? locationReadingFromJson(json['lastReading'] as Map<String, dynamic>)
          : null,
    );

/// The body of `PUT /api/admin/hosts/{id}/location-override`. Null means "use the fleet setting", and is sent as null
/// (not left out) so clearing an override actually clears it.
Map<String, Object?> locationOverrideToJson({bool? enabled, int? intervalMinutes}) =>
    {'enabled': enabled, 'intervalMinutes': intervalMinutes};
