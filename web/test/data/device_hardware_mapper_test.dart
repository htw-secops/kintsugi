import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/device_report_mapper.dart';

/// `DeviceReportHardwareDto` and `HardwareFacts` are hand-mirrored from the server, and `HardwareFacts` from the Windows
/// agent's `hardware_check.rs`: nothing in CI compares them, so the field names are pinned here.
void main() {
  test('the hardware check is read with the names the server writes', () {
    final check = deviceHardwareCheckOrNullFromJson({
      'collectedUtc': '2026-11-30T06:00:00Z',
      'facts': {
        'machine': {'manufacturer': 'HP', 'model': 'HP ProBook 4 G1i', 'biosVersion': 'X72 Ver. 01.05.04'},
        'fatalErrors': [
          {
            'occurredUtc': '2026-11-09T07:02:49Z',
            'notify': 'BOOT',
            'sections': [
              {'kind': 'firmware-crashlog', 'severity': 'Fatal'},
              {'kind': 'firmware-crashlog', 'severity': 'Fatal'},
              {'kind': 'memory', 'fru': 'DIMM A1', 'detail': 'bank 2'},
            ],
          },
        ],
        'shutdowns': [
          {'occurredUtc': '2026-11-09T07:00:00Z', 'onAc': false, 'chargePercent': 4},
          {'occurredUtc': '2026-11-03T19:20:00Z'},
        ],
        'battery': {'designMwh': 50000, 'fullChargeMwh': 25000, 'cycleCount': 400, 'wearPercent': 50},
        'disks': [
          {'name': 'SK hynix BC901', 'health': 'Healthy', 'wearPercent': 3, 'readErrorsUncorrected': 0},
        ],
        'memoryTest': {'scheduledUtc': '2026-11-30T06:00:00Z'},
        'deviceUpdates': {
          'offered': [
            {'title': 'HP Inc. System Driver Update (1.88.4838.0)', 'updateId': 'x', 'driverClass': 'OtherHardware'},
          ],
        },
        'actions': [
          {'action': 'memory-test', 'outcome': 'done'},
        ],
      },
      'bios': {'verdict': 'Current', 'installed': 'X72 Ver. 01.05.04', 'latest': '01.05.04', 'source': 'HP'},
      'asked': ['memory-test', 'device-updates'],
    })!;

    expect(check.manufacturer, 'HP');
    expect((check.biosVerdict, check.latestBios, check.latestBiosSource), ('Current', '01.05.04', 'HP'));
    expect(check.fatalRecords.single.notify, 'BOOT');
    expect(check.fatalRecords.single.kinds, ['firmware-crashlog', 'memory']);
    expect(check.fatalRecords.single.parts, ['DIMM A1, bank 2']);
    expect(check.shutdowns.map((s) => s.onAc), [false, null]);
    expect(check.shutdowns.first.chargePercent, 4);
    expect((check.batteryWearPercent, check.batteryCycles), (50, 400));
    expect(check.disks.single.health, 'Healthy');
    expect(check.memoryTestScheduledUtc, isNotNull);
    expect(check.memoryTestPassed, isNull);
    expect(check.offeredUpdates, ['HP Inc. System Driver Update (1.88.4838.0)']);
    expect(check.fixes.single.action, 'memory-test');
    expect(check.asked, ['memory-test', 'device-updates']);
  });

  test('a server older than the hardware check sends none, which is no panel', () {
    expect(deviceHardwareCheckOrNullFromJson(null), isNull);
    expect(deviceReportFromJson({'host': <String, dynamic>{}, 'health': <String, dynamic>{}}).hardware, isNull);
  });
}
