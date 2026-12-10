import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/hardware_inventory_mapper.dart';
import 'package:kintsugi_web/domain/entities/hardware_inventory.dart';
import 'package:kintsugi_web/presentation/hosts/host_hardware_panel.dart';

/// `HostDto.hardwareInventory` as the host page reads it (IP-1135). The inventory is the same vector the server's
/// `HostHardwareInventoryTests` and the Windows agent's `the_json_is_the_shape_the_server_reads` pin, so a field renamed
/// on any of the three sides fails here or there. Hand-mirrored (see `.claude/rules/hand-mirrored-dtos.md`); placeholders
/// only.
void main() {
  const inventory = {
    'machine': {
      'manufacturer': 'HP',
      'model': 'HP ProBook 440 G9',
      'memoryBytes': 17179869184,
      'cpu': '12th Gen Intel(R) Core(TM) i5-1235U',
      'systemDiskBytes': 512110190592,
      'batteryPresent': true,
      'domainJoined': false,
      'diskSerials': ['ACE4_0000_0000_0001.'],
    },
    'cellular': {
      'simStatus': 'installed',
      'readyState': 'Device Ready',
      'iccid': '8900000000000000001',
      'imsi': '001010000000001',
      'carrier': 'Example Mobile',
      'phoneNumber': '+61491570156',
      'imei': '350000000000001',
      'esimImei': '350000000000002',
      'eid': '89049032000000000000000000000001',
      'esimProfileState': 'active',
    },
    'monitors': [
      {
        'manufacturerCode': 'DEL',
        'model': 'DELL P2422H',
        'serial': 'ABC1234',
        'diagonalInches': 24,
        'widthPixels': 1920,
        'heightPixels': 1080,
      },
    ],
  };

  test('reads every field the server sends', () {
    final hardware = hostHardwareFromJson({
      'id': 'a',
      'hardwareInventory': inventory,
      'hardwareInventoryReportedUtc': '2026-12-10T01:00:00+00:00',
    });

    expect(
      hardware,
      HostHardware(
        machine: const HardwareMachine(
          manufacturer: 'HP',
          model: 'HP ProBook 440 G9',
          memoryBytes: 17179869184,
          cpu: '12th Gen Intel(R) Core(TM) i5-1235U',
          systemDiskBytes: 512110190592,
          batteryPresent: true,
          domainJoined: false,
          diskSerials: ['ACE4_0000_0000_0001.'],
        ),
        cellular: const HardwareCellular(
          simStatus: 'installed',
          readyState: 'Device Ready',
          iccid: '8900000000000000001',
          imsi: '001010000000001',
          carrier: 'Example Mobile',
          phoneNumber: '+61491570156',
          imei: '350000000000001',
          esimImei: '350000000000002',
          eid: '89049032000000000000000000000001',
          esimProfileState: 'active',
        ),
        monitors: const [
          HardwareMonitor(
            manufacturerCode: 'DEL',
            model: 'DELL P2422H',
            serial: 'ABC1234',
            diagonalInches: 24,
            widthPixels: 1920,
            heightPixels: 1080,
          ),
        ],
        reportedUtc: DateTime.utc(2026, 12, 10, 1).toLocal(),
      ),
    );
  });

  test('an older server, or a host with nothing reported, reads as empty', () {
    expect(hostHardwareFromJson({'id': 'a'}).isEmpty, isTrue);
    expect(hostHardwareFromJson({'id': 'a', 'hardwareInventory': null}).isEmpty, isTrue);
  });

  test('absent is unknown, and an empty list is a real answer', () {
    final hardware = hostHardwareFromJson({
      'hardwareInventory': {
        'machine': {'manufacturer': 'Dell Inc.', 'diskSerials': []},
        'monitors': [
          {'model': 'no serial'},
          {'serial': 'S1'},
        ],
      },
    });
    expect(hardware.machine!.model, isNull);
    expect(hardware.machine!.diskSerials, isEmpty);
    expect(hardware.cellular, isNull);
    expect(hardware.monitors, [const HardwareMonitor(serial: 'S1')]);
  });

  test('sizes read the way an administrator expects', () {
    expect(formatMemory(17179869184), '16 GB');
    expect(formatDiskSize(512110190592), '512 GB');
    expect(formatDiskSize(2000398934016), '2.0 TB');
    expect(simStatusLabel('notInserted', 'SIM not inserted'), 'Not inserted (SIM not inserted)');
    expect(describeMonitor(const HardwareMonitor(serial: 'X1', manufacturerCode: 'DEL', diagonalInches: 27)), 'DEL · 27" · serial X1');
  });

  testWidgets('the cellular and monitor parts are hidden when empty', (tester) async {
    Future<void> pump(HostHardware hardware) => tester.pumpWidget(
          MaterialApp(home: Scaffold(body: ListView(children: hardwareContent(hardware)))),
        );

    await pump(hostHardwareFromJson({'hardwareInventory': inventory, 'hardwareInventoryReportedUtc': '2026-12-10T01:00:00+00:00'}));
    expect(find.byKey(const Key('hardware-cellular')), findsOneWidget);
    expect(find.byKey(const Key('hardware-monitors')), findsOneWidget);
    expect(find.text('DELL P2422H'), findsOneWidget);
    expect(find.byKey(const Key('hardware-reported')), findsOneWidget);

    await pump(hostHardwareFromJson({
      'hardwareInventory': {
        'machine': {'model': 'OptiPlex 7010'},
        'monitors': <Object>[],
      },
    }));
    expect(find.byKey(const Key('hardware-cellular')), findsNothing);
    expect(find.byKey(const Key('hardware-monitors')), findsNothing);
    expect(find.text('OptiPlex 7010'), findsOneWidget);

    await pump(hostHardwareFromJson({'id': 'a'}));
    expect(find.textContaining('Not reported yet'), findsOneWidget);
  });

  testWidgets('the office the server placed the PC in, or why not, shows even before any hardware report (IP-1137)',
      (tester) async {
    Future<void> pump(Map<String, dynamic> host) => tester.pumpWidget(
          MaterialApp(home: Scaffold(body: ListView(children: hardwareContent(hostHardwareFromJson(host))))),
        );

    await pump({
      'office': {
        'status': 'InOffice',
        'locationId': 71,
        'network': '192.0.2.0/24',
        'locationName': 'Office A',
        'reason': 'In the office at Snipe-IT location 71 (Office A), by network 192.0.2.0/24.',
      },
    });
    expect(find.text('Office A (location 71), by 192.0.2.0/24'), findsOneWidget);
    expect(find.textContaining('Not reported yet'), findsOneWidget);

    await pump({
      'office': {'status': 'NotOnOfficeAddress', 'reason': 'Its last check-in came from 198.51.100.7, which is not an office internet address.'},
      'hardwareInventory': {'machine': {'model': 'OptiPlex 7010'}},
    });
    expect(find.text('Not in an office'), findsOneWidget);
    expect(find.textContaining('198.51.100.7'), findsOneWidget);
    expect(find.text('OptiPlex 7010'), findsOneWidget);

    await pump({'id': 'a'});
    expect(find.byKey(const Key('hardware-office')), findsNothing);
  });
}
