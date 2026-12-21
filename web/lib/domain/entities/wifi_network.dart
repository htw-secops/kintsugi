/// The Wi-Fi screen's shapes: networks Kintsugi keeps on Windows, macOS and Linux devices (IP-1266).
/// Mirrors `Kintsugi.Application/Wifi/WifiDtos.cs` by hand — see `.claude/rules/hand-mirrored-dtos.md`.
///
/// **There is no passphrase on any shape read from the server**, on purpose: it is write-only. It exists
/// only on [WifiNetworkDraft], which the dialog builds and the repository sends.
///
/// [WifiSecurity] crosses the wire as its **name** and is part of the text a network's signature covers,
/// so renaming a [WifiSecurity.wireName] is not safe; reordering is.
library;

import 'dart:convert';

import 'package:equatable/equatable.dart';

enum WifiSecurity {
  wpa2Personal('Wpa2Personal', 'WPA2-Personal'),
  wpa3Personal('Wpa3Personal', 'WPA3-Personal'),
  wpa2Wpa3Personal('Wpa2Wpa3Personal', 'WPA2/WPA3-Personal');

  const WifiSecurity(this.wireName, this.label);

  final String wireName;
  final String label;
}

/// What a device last said about one network, or [waiting] when it has not reported yet.
enum WifiHostState {
  installed('Installed', 'Installed', 'up-to-date'),
  failed('Failed', 'Failed', 'patch-failed'),
  notApplicable('NotApplicable', 'No Wi-Fi', 'unknown'),
  waiting('Waiting', 'Waiting', 'unknown');

  const WifiHostState(this.wireName, this.label, this.statusKey);

  final String wireName;
  final String label;
  final String statusKey;
}

/// The field rules of the wire contract, checked here only to save a round trip: the server is the
/// authority and every agent checks them again. [problem]s are the messages the dialog shows.
const wifiMaxSsidBytes = 32;
const wifiMinPasswordLength = 8;
const wifiMaxPasswordLength = 63;
const wifiMaxReplaces = 20;

/// Why [ssid] is not a usable network name, or null. Counts bytes, not characters.
String? wifiSsidProblem(String ssid, {String what = 'The network name'}) {
  if (ssid.isEmpty) return '$what cannot be empty.';
  if (utf8.encode(ssid).length > wifiMaxSsidBytes) {
    return '$what is longer than $wifiMaxSsidBytes bytes of UTF-8 (accented and non-Latin characters take more than one).';
  }
  if (ssid.runes.any((r) => r < 0x20 || (r >= 0x7f && r <= 0x9f))) return '$what cannot contain control characters.';
  if (ssid.startsWith(' ') || ssid.endsWith(' ')) return '$what cannot start or end with a space.';
  if (ssid.startsWith('-')) return "$what cannot start with '-'.";
  return null;
}

/// Why [password] is not a valid WPA passphrase, or null: 8–63 printable ASCII characters.
String? wifiPasswordProblem(String password) {
  if (password.length < wifiMinPasswordLength || password.length > wifiMaxPasswordLength) {
    return 'The password must be $wifiMinPasswordLength to $wifiMaxPasswordLength characters.';
  }
  if (password.runes.any((r) => r < 0x20 || r > 0x7e)) {
    return 'The password can use only printable ASCII characters.';
  }
  return null;
}

class WifiPilotHost extends Equatable {
  const WifiPilotHost({required this.id, required this.name});

  final String id;
  final String name;

  @override
  List<Object?> get props => [id, name];
}

/// One network with how far it has got. Mirrors `WifiNetworkDto`.
class WifiNetwork extends Equatable {
  const WifiNetwork({
    required this.id,
    required this.ssid,
    this.security,
    this.hidden = false,
    this.windows = true,
    this.macOs = true,
    this.linux = true,
    this.everyone = false,
    this.pilotHosts = const [],
    this.replaces = const [],
    this.revision = 1,
    this.updatedUtc,
    this.updatedBy,
    this.served = 0,
    this.current = 0,
    this.older = 0,
    this.failed = 0,
    this.notApplicable = 0,
    this.waiting = 0,
    this.joinedCurrent = 0,
    this.installedAnyRevision = 0,
  });

  final String id;
  final String ssid;

  /// Null for a name this client does not know: the dialog then asks, rather than saving a guess.
  final WifiSecurity? security;
  final bool hidden;
  final bool windows;
  final bool macOs;
  final bool linux;
  final bool everyone;
  final List<WifiPilotHost> pilotHosts;
  final List<String> replaces;
  final int revision;
  final DateTime? updatedUtc;
  final String? updatedBy;
  final int served;
  final int current;
  final int older;
  final int failed;
  final int notApplicable;
  final int waiting;
  final int joinedCurrent;
  final int installedAnyRevision;

  /// The platforms it goes to, as words.
  List<String> get platforms => [if (windows) 'Windows', if (macOs) 'macOS', if (linux) 'Linux'];

  /// Whether a save that changes the name, security, password, hidden flag or replaces touches devices already
  /// holding it (the dialog's confirmation).
  int get onDevices => current + older;

  @override
  List<Object?> get props => [
        id, ssid, security, hidden, windows, macOs, linux, everyone, pilotHosts, replaces, revision, updatedUtc,
        updatedBy, served, current, older, failed, notApplicable, waiting, joinedCurrent, installedAnyRevision,
      ];
}

/// One device a network is served to. Mirrors `WifiNetworkHostDto`.
class WifiNetworkHost extends Equatable {
  const WifiNetworkHost({
    required this.hostId,
    required this.hostname,
    this.platform = '',
    this.state = WifiHostState.waiting,
    this.revision,
    this.detail,
    this.reportedUtc,
    this.lastJoinedUtc,
    this.lastJoinedRevision,
  });

  final String hostId;
  final String hostname;
  final String platform;
  final WifiHostState state;
  final int? revision;
  final String? detail;
  final DateTime? reportedUtc;
  final DateTime? lastJoinedUtc;
  final int? lastJoinedRevision;

  @override
  List<Object?> get props =>
      [hostId, hostname, platform, state, revision, detail, reportedUtc, lastJoinedUtc, lastJoinedRevision];
}

/// One network on a device's Wi-Fi panel. Mirrors `HostWifiDto`.
class HostWifi extends Equatable {
  const HostWifi({
    required this.networkId,
    required this.ssid,
    this.networkRevision = 1,
    this.state = WifiHostState.waiting,
    this.revision,
    this.detail,
    this.reportedUtc,
    this.lastJoinedUtc,
    this.lastJoinedRevision,
  });

  final String networkId;
  final String ssid;
  final int networkRevision;
  final WifiHostState state;
  final int? revision;
  final String? detail;
  final DateTime? reportedUtc;
  final DateTime? lastJoinedUtc;
  final int? lastJoinedRevision;

  @override
  List<Object?> get props =>
      [networkId, ssid, networkRevision, state, revision, detail, reportedUtc, lastJoinedUtc, lastJoinedRevision];
}

/// What the dialog sends: `SaveWifiNetworkRequest`. [password] is null or empty to keep the stored one on an
/// edit. Its [toString] hides it, and it is left out of [props] so a draft is never printed by a failing test.
class WifiNetworkDraft extends Equatable {
  const WifiNetworkDraft({
    required this.ssid,
    required this.security,
    this.password,
    this.hidden = false,
    this.windows = true,
    this.macOs = true,
    this.linux = true,
    this.everyone = false,
    this.hostNames = const [],
    this.replaces = const [],
  });

  final String ssid;
  final WifiSecurity security;
  final String? password;
  final bool hidden;
  final bool windows;
  final bool macOs;
  final bool linux;
  final bool everyone;
  final List<String> hostNames;
  final List<String> replaces;

  Map<String, Object?> toJson() => {
        'ssid': ssid,
        'security': security.wireName,
        if (password != null && password!.isNotEmpty) 'passphrase': password,
        'hidden': hidden,
        'windows': windows,
        'macOs': macOs,
        'linux': linux,
        'everyone': everyone,
        'hostNames': hostNames,
        'replaces': replaces,
      };

  @override
  String toString() => 'WifiNetworkDraft($ssid)';

  @override
  List<Object?> get props =>
      [ssid, security, password?.length, hidden, windows, macOs, linux, everyone, hostNames, replaces];
}
