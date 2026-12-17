import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/wifi_network_mapper.dart';
import 'package:kintsugi_web/domain/entities/wifi_network.dart';

/// The Wi-Fi DTOs pinned as `AdminWifiNetworksController` writes them (`Kintsugi.Application/Wifi/WifiDtos.cs`):
/// camelCase, the security and state as **names**. Nothing else cross-checks the two sides. Names are made up.
void main() {
  const networkJson = {
    'id': '7a1c3f4e-0000-4000-8000-000000000001',
    'ssid': 'Example Corp Wi-Fi',
    'security': 'Wpa2Wpa3Personal',
    'hidden': true,
    'windows': true,
    'macOs': false,
    'linux': true,
    'everyone': false,
    'pilotHosts': [
      {'id': '7a1c3f4e-0000-4000-8000-0000000000a1', 'name': 'TEST-PC-01'},
    ],
    'replaces': ['Example Old'],
    'revision': 3,
    'updatedUtc': '2026-12-18T01:02:03+00:00',
    'updatedBy': 'admin@example.com',
    'served': 10,
    'current': 6,
    'older': 1,
    'failed': 1,
    'notApplicable': 1,
    'waiting': 1,
    'joinedCurrent': 4,
    'installedAnyRevision': 7,
  };

  test('reads a network, with every count', () {
    final n = wifiNetworkFromJson(networkJson);
    expect(n.ssid, 'Example Corp Wi-Fi');
    expect(n.security, WifiSecurity.wpa2Wpa3Personal);
    expect(n.hidden, isTrue);
    expect([n.windows, n.macOs, n.linux], [true, false, true]);
    expect(n.pilotHosts.single.name, 'TEST-PC-01');
    expect(n.replaces, ['Example Old']);
    expect(n.revision, 3);
    expect(n.updatedBy, 'admin@example.com');
    expect([n.served, n.current, n.older, n.failed, n.notApplicable, n.waiting, n.joinedCurrent, n.installedAnyRevision],
        [10, 6, 1, 1, 1, 1, 4, 7]);
    expect(n.onDevices, 7);
  });

  test('an unknown security name reads as null rather than a guess', () {
    expect(wifiNetworkFromJson({...networkJson, 'security': 'Enterprise'}).security, isNull);
    expect(wifiSecurityFromJson('Wpa3Personal'), WifiSecurity.wpa3Personal);
  });

  test('the security labels', () {
    expect({for (final s in WifiSecurity.values) s.wireName: s.label}, {
      'Wpa2Personal': 'WPA2-Personal',
      'Wpa3Personal': 'WPA3-Personal',
      'Wpa2Wpa3Personal': 'WPA2/WPA3-Personal',
    });
  });

  test('reads a device row, and an unknown state is waiting', () {
    final host = wifiNetworkHostFromJson({
      'hostId': 'h1',
      'hostname': 'TEST-PC-01',
      'platform': 'Windows',
      'state': 'NotApplicable',
      'revision': 2,
      'detail': 'no radio',
      'reportedUtc': '2026-12-18T01:00:00+00:00',
      'lastJoinedUtc': '2026-12-18T00:00:00+00:00',
      'lastJoinedRevision': 2,
    });
    expect(host.state, WifiHostState.notApplicable);
    expect(host.lastJoinedRevision, 2);
    expect(wifiNetworkHostFromJson({'hostId': 'h2', 'hostname': 'X', 'state': 'Waiting'}).state, WifiHostState.waiting);
    expect(wifiNetworkHostFromJson({'hostId': 'h2', 'hostname': 'X', 'state': 'Bogus'}).state, WifiHostState.waiting);
    expect(wifiNetworkHostFromJson({'hostId': 'h2', 'hostname': 'X', 'state': 'Waiting'}).revision, isNull);
  });

  test('reads the host panel row', () {
    final row = hostWifiFromJson({'networkId': 'n1', 'ssid': 'Example', 'networkRevision': 4, 'state': 'Installed', 'revision': 4});
    expect(row.state, WifiHostState.installed);
    expect(row.networkRevision, 4);
  });

  test('a draft sends the password only when there is one, and never prints it', () {
    const withKey = WifiNetworkDraft(ssid: 'Example', security: WifiSecurity.wpa2Personal, password: 'correct horse battery');
    expect(withKey.toJson()['passphrase'], 'correct horse battery');
    expect(withKey.toJson()['security'], 'Wpa2Personal');
    expect(withKey.toString(), isNot(contains('correct horse')));
    expect(const WifiNetworkDraft(ssid: 'Example', security: WifiSecurity.wpa2Personal, password: '').toJson().containsKey('passphrase'), isFalse);
    expect(const WifiNetworkDraft(ssid: 'Example', security: WifiSecurity.wpa2Personal).toJson().containsKey('passphrase'), isFalse);
    expect(jsonEncode(withKey.toJson()), contains('hostNames'));
  });

  test('the field rules count bytes', () {
    expect(wifiSsidProblem('a' * 32), isNull);
    expect(wifiSsidProblem('é' * 16), isNull);
    expect(wifiSsidProblem('é' * 16 + 'a'), isNotNull);
    expect(wifiSsidProblem(' lead'), isNotNull);
    expect(wifiSsidProblem('-dash'), isNotNull);
    expect(wifiSsidProblem('tab\there'), isNotNull);
    expect(wifiSsidProblem(''), isNotNull);
    expect(wifiPasswordProblem('1234567'), isNotNull);
    expect(wifiPasswordProblem('12345678'), isNull);
    expect(wifiPasswordProblem('x' * 63), isNull);
    expect(wifiPasswordProblem('x' * 64), isNotNull);
    expect(wifiPasswordProblem('pässword123'), isNotNull);
  });
}
