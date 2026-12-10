import '../../core/network/json_reader.dart';
import '../../domain/entities/hardware_inventory.dart';

/// Reads `HostDto.hardwareInventory`, `hardwareInventoryReportedUtc` and `office` (IP-1137) from the single-host read
/// (`GET /api/hosts/{id}`; the list never carries them). Hand-mirrored from the server's `HardwareInventory`
/// record (`src/Kintsugi.Application/Hosts/HardwareInventory.cs`), which mirrors the Windows agent's
/// `hardware_inventory.rs`; see `.claude/rules/hand-mirrored-dtos.md`. Pinned by
/// `test/data/hardware_inventory_mapper_test.dart`. Every field may be absent: an older server sends none, and
/// the server leaves out whatever the agent could not tell.
HostHardware hostHardwareFromJson(Map<String, dynamic> host) {
  final inventory = host['hardwareInventory'];
  final json = inventory is Map<String, dynamic> ? inventory : const <String, dynamic>{};
  return HostHardware(
    office: switch (host['office']) {
      final Map<String, dynamic> o when o['status'] is String => HostOffice(
          status: o['status'] as String,
          reason: _text(o['reason']) ?? '',
          locationId: _number(o['locationId']),
          network: _text(o['network']),
          locationName: _text(o['locationName']),
        ),
      _ => null,
    },
    machine: switch (json['machine']) {
      final Map<String, dynamic> m => HardwareMachine(
          manufacturer: _text(m['manufacturer']),
          model: _text(m['model']),
          memoryBytes: _number(m['memoryBytes']),
          cpu: _text(m['cpu']),
          systemDiskBytes: _number(m['systemDiskBytes']),
          batteryPresent: m['batteryPresent'] as bool?,
          domainJoined: m['domainJoined'] as bool?,
          diskSerials: m['diskSerials'] is List ? [for (final s in m['diskSerials'] as List) ?_text(s)] : null,
        ),
      _ => null,
    },
    cellular: switch (json['cellular']) {
      final Map<String, dynamic> c => HardwareCellular(
          simStatus: _text(c['simStatus']),
          readyState: _text(c['readyState']),
          iccid: _text(c['iccid']),
          imsi: _text(c['imsi']),
          carrier: _text(c['carrier']),
          phoneNumber: _text(c['phoneNumber']),
          imei: _text(c['imei']),
          esimImei: _text(c['esimImei']),
          eid: _text(c['eid']),
          esimProfileState: _text(c['esimProfileState']),
        ),
      _ => null,
    },
    monitors: json['monitors'] is List
        ? [
            for (final m in json['monitors'] as List)
              if (m is Map<String, dynamic> && _text(m['serial']) != null)
                HardwareMonitor(
                  manufacturerCode: _text(m['manufacturerCode']),
                  model: _text(m['model']),
                  serial: _text(m['serial'])!,
                  diagonalInches: _number(m['diagonalInches']),
                  widthPixels: _number(m['widthPixels']),
                  heightPixels: _number(m['heightPixels']),
                ),
          ]
        : null,
    reportedUtc: dateTimeFromJson(host['hardwareInventoryReportedUtc']),
  );
}

String? _text(Object? raw) => raw is String && raw.trim().isNotEmpty ? raw.trim() : null;

int? _number(Object? raw) => raw is num ? raw.toInt() : null;
