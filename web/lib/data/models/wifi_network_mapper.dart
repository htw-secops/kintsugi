/// Reads the Wi-Fi screen's DTOs (`Kintsugi.Application/Wifi/WifiDtos.cs`). Hand-mirrored — see
/// `.claude/rules/hand-mirrored-dtos.md`; `test/data/wifi_network_mapper_test.dart` is what notices drift.
///
/// `WifiSecurity` and the install state cross as **names**. A security name this client does not know reads as
/// null rather than a guess, so the edit dialog asks instead of saving one. A state it does not know reads as
/// waiting. No DTO read here has a passphrase: the server never sends one.
library;

import '../../core/network/json_reader.dart';
import '../../domain/entities/wifi_network.dart';

WifiSecurity? wifiSecurityFromJson(Object? raw) => raw is String
    ? enumFromJson<WifiSecurity?>(raw, WifiSecurity.values, [for (final v in WifiSecurity.values) v.wireName], null)
    : null;

WifiHostState wifiHostStateFromJson(Object? raw) => raw is String
    ? enumFromJson<WifiHostState>(
        raw, WifiHostState.values, [for (final v in WifiHostState.values) v.wireName], WifiHostState.waiting)
    : WifiHostState.waiting;

int _int(Object? raw, [int fallback = 0]) => (raw as num?)?.toInt() ?? fallback;

int? _intOrNull(Object? raw) => (raw as num?)?.toInt();

String? _text(Object? raw) => raw is String && raw.isNotEmpty ? raw : null;

String _id(Object? raw) => raw?.toString() ?? '';

WifiPilotHost wifiPilotHostFromJson(Map<String, dynamic> json) =>
    WifiPilotHost(id: _id(json['id']), name: json['name'] as String? ?? '');

WifiNetwork wifiNetworkFromJson(Map<String, dynamic> json) => WifiNetwork(
      id: _id(json['id']),
      ssid: json['ssid'] as String? ?? '',
      security: wifiSecurityFromJson(json['security']),
      hidden: json['hidden'] as bool? ?? false,
      windows: json['windows'] as bool? ?? false,
      macOs: json['macOs'] as bool? ?? false,
      linux: json['linux'] as bool? ?? false,
      everyone: json['everyone'] as bool? ?? false,
      pilotHosts: listFromJson(json['pilotHosts'], wifiPilotHostFromJson),
      replaces: stringListFromJson(json['replaces']),
      revision: _int(json['revision'], 1),
      updatedUtc: dateTimeFromJson(json['updatedUtc']),
      updatedBy: _text(json['updatedBy']),
      served: _int(json['served']),
      current: _int(json['current']),
      older: _int(json['older']),
      failed: _int(json['failed']),
      notApplicable: _int(json['notApplicable']),
      waiting: _int(json['waiting']),
      joinedCurrent: _int(json['joinedCurrent']),
      installedAnyRevision: _int(json['installedAnyRevision']),
    );

WifiNetworkHost wifiNetworkHostFromJson(Map<String, dynamic> json) => WifiNetworkHost(
      hostId: _id(json['hostId']),
      hostname: json['hostname'] as String? ?? '',
      platform: json['platform'] as String? ?? '',
      state: wifiHostStateFromJson(json['state']),
      revision: _intOrNull(json['revision']),
      detail: _text(json['detail']),
      reportedUtc: dateTimeFromJson(json['reportedUtc']),
      lastJoinedUtc: dateTimeFromJson(json['lastJoinedUtc']),
      lastJoinedRevision: _intOrNull(json['lastJoinedRevision']),
    );

HostWifi hostWifiFromJson(Map<String, dynamic> json) => HostWifi(
      networkId: _id(json['networkId']),
      ssid: json['ssid'] as String? ?? '',
      networkRevision: _int(json['networkRevision'], 1),
      state: wifiHostStateFromJson(json['state']),
      revision: _intOrNull(json['revision']),
      detail: _text(json['detail']),
      reportedUtc: dateTimeFromJson(json['reportedUtc']),
      lastJoinedUtc: dateTimeFromJson(json['lastJoinedUtc']),
      lastJoinedRevision: _intOrNull(json['lastJoinedRevision']),
    );
