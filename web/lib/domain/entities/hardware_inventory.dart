import 'package:equatable/equatable.dart';

/// What a Windows PC is made of, as its agent last reported it, and when (IP-1135). The server's
/// `HostDto.hardwareInventory` and `hardwareInventoryReportedUtc`, read by `hostHardwareFromJson`.
/// Every fact may be null: null is "the agent could not tell", never "none".
class HostHardware extends Equatable {
  const HostHardware({this.machine, this.cellular, this.monitors, this.reportedUtc});

  final HardwareMachine? machine;

  /// Present only on a PC with mobile broadband hardware.
  final HardwareCellular? cellular;

  /// Null when the monitors could not be read; empty when none is attached.
  final List<HardwareMonitor>? monitors;

  final DateTime? reportedUtc;

  /// Nothing reported yet: an agent too old to send it, or a PC that has not checked in since.
  bool get isEmpty => machine == null && cellular == null && monitors == null;

  @override
  List<Object?> get props => [machine, cellular, monitors, reportedUtc];
}

class HardwareMachine extends Equatable {
  const HardwareMachine({
    this.manufacturer,
    this.model,
    this.memoryBytes,
    this.cpu,
    this.systemDiskBytes,
    this.batteryPresent,
    this.domainJoined,
    this.diskSerials,
  });

  final String? manufacturer;
  final String? model;
  final int? memoryBytes;
  final String? cpu;
  final int? systemDiskBytes;
  final bool? batteryPresent;
  final bool? domainJoined;
  final List<String>? diskSerials;

  @override
  List<Object?> get props => [manufacturer, model, memoryBytes, cpu, systemDiskBytes, batteryPresent, domainJoined, diskSerials];
}

class HardwareCellular extends Equatable {
  const HardwareCellular({
    this.simStatus,
    this.readyState,
    this.iccid,
    this.imsi,
    this.carrier,
    this.phoneNumber,
    this.imei,
    this.esimImei,
    this.eid,
    this.esimProfileState,
  });

  /// One of the server's `HardwareInventory.SimStatuses`: `installed`, `notInserted`, `esimNoProfile`, `modemDisabled`.
  final String? simStatus;
  final String? readyState;
  final String? iccid;
  final String? imsi;
  final String? carrier;
  final String? phoneNumber;
  final String? imei;
  final String? esimImei;
  final String? eid;

  /// One of `active`, `noProfile`, `present`, `slotEmpty`.
  final String? esimProfileState;

  @override
  List<Object?> get props => [simStatus, readyState, iccid, imsi, carrier, phoneNumber, imei, esimImei, eid, esimProfileState];
}

class HardwareMonitor extends Equatable {
  const HardwareMonitor({
    required this.serial,
    this.manufacturerCode,
    this.model,
    this.diagonalInches,
    this.widthPixels,
    this.heightPixels,
  });

  final String? manufacturerCode;
  final String? model;
  final String serial;
  final int? diagonalInches;
  final int? widthPixels;
  final int? heightPixels;

  @override
  List<Object?> get props => [manufacturerCode, model, serial, diagonalInches, widthPixels, heightPixels];
}
