import 'package:equatable/equatable.dart';

/// The fleet's device-location setting (IP-1218). Off unless an administrator turns it on; a host can override the switch
/// and the interval ([HostLocationSummary]). The limits live on the server (`LocationSettings`): this client carries them only
/// as the hints it prints.
class LocationSettings extends Equatable {
  const LocationSettings({this.enabled = false, this.intervalMinutes = 60, this.retentionDays = 30});

  final bool enabled;
  final int intervalMinutes;
  final int retentionDays;

  @override
  List<Object?> get props => [enabled, intervalMinutes, retentionDays];
}

/// What is in force for one host: its own override, else the fleet's.
class HostLocationPolicy extends Equatable {
  const HostLocationPolicy({required this.enabled, required this.intervalMinutes});

  final bool enabled;
  final int intervalMinutes;

  @override
  List<Object?> get props => [enabled, intervalMinutes];
}

/// How an agent's last attempt to locate the device went. Spelled on the wire as the camelCase words in [wireName]; a word
/// this client does not know reads as [error].
enum LocationStatus {
  ok('ok', 'Located'),
  deviceLocationOff('deviceLocationOff', 'Location is off on the device'),
  serviceDisabled('serviceDisabled', 'The location service is disabled'),
  accessDenied('accessDenied', 'Location access is denied'),
  noFix('noFix', 'No position found'),
  error('error', 'Failed');

  const LocationStatus(this.wireName, this.label);

  final String wireName;
  final String label;

  static LocationStatus? parse(Object? raw) {
    if (raw is! String || raw.isEmpty) return null;
    for (final status in values) {
      if (status.wireName.toLowerCase() == raw.toLowerCase()) return status;
    }
    return error;
  }
}

/// One reading. [source] and [trigger] are kept as the wire words (`wifi`, `ipAddress`, `networkChange`...), which are also
/// fit to show once spaced: a newer agent's new word still displays.
class LocationReading extends Equatable {
  const LocationReading({
    required this.capturedUtc,
    required this.latitude,
    required this.longitude,
    required this.accuracyMetres,
    required this.source,
    required this.trigger,
  });

  final DateTime capturedUtc;
  final double latitude;
  final double longitude;
  final double accuracyMetres;
  final String source;
  final String trigger;

  @override
  List<Object?> get props => [capturedUtc, latitude, longitude, accuracyMetres, source, trigger];
}

/// One pin on the fleet map: a host's newest reading and its status.
class LatestHostLocation extends Equatable {
  const LatestHostLocation({
    required this.hostId,
    required this.hostName,
    required this.person,
    required this.reading,
    required this.status,
    required this.statusDetail,
    required this.statusUtc,
  });

  final String hostId;
  final String hostName;

  /// The short name or last signed-in user; null makes the UI show [hostName].
  final String? person;
  final LocationReading reading;
  final LocationStatus? status;
  final String? statusDetail;
  final DateTime? statusUtc;

  String get label => person ?? hostName;

  /// Older than a day is drawn grey: the device has not reported in a while.
  bool isStale(DateTime now) => now.toUtc().difference(reading.capturedUtc.toUtc()) > const Duration(hours: 24);

  @override
  List<Object?> get props => [hostId, hostName, person, reading, status, statusDetail, statusUtc];
}

/// The host details panel's location section.
class HostLocationSummary extends Equatable {
  const HostLocationSummary({
    required this.enabledOverride,
    required this.intervalMinutesOverride,
    required this.effective,
    required this.status,
    required this.statusDetail,
    required this.statusUtc,
    required this.lastReading,
  });

  /// Null is "use the fleet setting", for each field on its own.
  final bool? enabledOverride;
  final int? intervalMinutesOverride;
  final HostLocationPolicy effective;
  final LocationStatus? status;
  final String? statusDetail;
  final DateTime? statusUtc;
  final LocationReading? lastReading;

  @override
  List<Object?> get props =>
      [enabledOverride, intervalMinutesOverride, effective, status, statusDetail, statusUtc, lastReading];
}

/// "wifi" -> "Wi-Fi", "ipAddress" -> "IP address", "networkChange" -> "Network change", for display.
String locationWordLabel(String word) => switch (word) {
      'wifi' => 'Wi-Fi',
      'ipAddress' => 'IP address',
      'satellite' => 'Satellite',
      'cellular' => 'Cellular',
      'unknown' => 'Unknown',
      'timer' => 'Timer',
      'wake' => 'Woke from sleep',
      'networkChange' => 'Network change',
      _ => word,
    };
