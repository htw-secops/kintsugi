/// Reads the Printers screen's DTOs (`Kintsugi.Application/Printers/PrinterDtos.cs`). Hand-mirrored —
/// see `.claude/rules/hand-mirrored-dtos.md`; nothing in CI cross-checks this against the C# records,
/// which is what `test/data/printer_mapper_test.dart` is for.
///
/// `PrinterDuplex`, `PrinterSecurePrint`, `PrinterInstallState` and `PrinterMatch` cross as **names**.
/// A name this client does not know reads as null rather than a guess: for duplex and secure print
/// the edit dialog then asks, because saving a guess would sign it into every PC's queue.
library;

import '../../core/network/json_reader.dart';
import '../../domain/entities/printer.dart';

T? _named<T>(Object? raw, List<T> values, String Function(T) wireName) => raw is String
    ? enumFromJson<T?>(raw, values, [for (final v in values) wireName(v)], null)
    : null;

PrinterDuplex? printerDuplexFromJson(Object? raw) => _named(raw, PrinterDuplex.values, (v) => v.wireName);

PrinterSecurePrint? printerSecurePrintFromJson(Object? raw) =>
    _named(raw, PrinterSecurePrint.values, (v) => v.wireName);

PrinterInstallState? printerInstallStateFromJson(Object? raw) =>
    _named(raw, PrinterInstallState.values, (v) => v.wireName);

PrinterMatch? printerMatchFromJson(Object? raw) => _named(raw, PrinterMatch.values, (v) => v.wireName);

int _int(Object? raw) => (raw as num?)?.toInt() ?? 0;

String? _text(Object? raw) => raw is String && raw.isNotEmpty ? raw : null;

String _id(Object? raw) => raw?.toString() ?? '';

Printer printerFromJson(Map<String, dynamic> json) => Printer(
      id: _id(json['id']),
      name: json['name'] as String? ?? '',
      address: json['address'] as String? ?? '',
      driverPackageId: _id(json['driverPackageId']),
      driverPackageFileName: json['driverPackageFileName'] as String? ?? '',
      driverName: json['driverName'] as String? ?? '',
      color: json['color'] as bool? ?? false,
      duplex: printerDuplexFromJson(json['duplex']),
      paper: json['paper'] as String? ?? '',
      securePrint: printerSecurePrintFromJson(json['securePrint']),
      replaces: stringListFromJson(json['replaces']),
      office: _text(json['office']),
      networks: stringListFromJson(json['networks']),
      networksActive: json['networksActive'] as bool? ?? false,
      assignedHostNames: stringListFromJson(json['assignedHostNames']),
      appliesTo: _int(json['appliesTo']),
      installed: _int(json['installed']),
      failed: _int(json['failed']),
      createdAtUtc: dateTimeFromJson(json['createdAtUtc']),
      updatedAtUtc: dateTimeFromJson(json['updatedAtUtc']),
      updatedBy: _text(json['updatedBy']),
      printDefaults: _text(json['printDefaults']),
    );

PrinterDriverPackage printerDriverPackageFromJson(Map<String, dynamic> json) => PrinterDriverPackage(
      id: _id(json['id']),
      fileName: json['fileName'] as String? ?? '',
      sha256: json['sha256'] as String? ?? '',
      sizeBytes: _int(json['sizeBytes']),
      uploadedBy: _text(json['uploadedBy']),
      uploadedUtc: dateTimeFromJson(json['uploadedUtc']),
      usedBy: _int(json['usedBy']),
    );

PrintersOverview printersOverviewFromJson(Map<String, dynamic> json) => PrintersOverview(
      printers: listFromJson(json['printers'], printerFromJson),
      driverPackages: listFromJson(json['driverPackages'], printerDriverPackageFromJson),
      officePublicAddresses: stringListFromJson(json['officePublicAddresses']),
    );

/// Whether [raw] is the `{printers, driverPackages}` screen state rather than an empty or partial answer.
bool isPrintersOverviewJson(Object? raw) => raw is Map<String, dynamic> && raw['printers'] is List;

PrinterHost printerHostFromJson(Map<String, dynamic> json) => PrinterHost(
      hostId: _id(json['hostId']),
      hostname: json['hostname'] as String? ?? '',
      ipAddress: _text(json['ipAddress']),
      match: printerMatchFromJson(json['match']),
      state: printerInstallStateFromJson(json['state']),
      detail: _text(json['detail']),
      reportedUtc: dateTimeFromJson(json['reportedUtc']),
    );

HostPrinter hostPrinterFromJson(Map<String, dynamic> json) => HostPrinter(
      printerId: _id(json['printerId']),
      name: json['name'] as String? ?? '',
      office: _text(json['office']),
      match: printerMatchFromJson(json['match']),
      isDefault: json['isDefault'] as bool? ?? false,
      state: printerInstallStateFromJson(json['state']),
      detail: _text(json['detail']),
      reportedUtc: dateTimeFromJson(json['reportedUtc']),
    );

PrinterImportRow printerImportRowFromJson(Map<String, dynamic> json) => PrinterImportRow(
      name: json['name'] as String? ?? '',
      office: _text(json['office']),
      network: _text(json['network']),
      driverPackage: _text(json['driverPackage']),
      skipped: _text(json['skipped']),
    );

PrinterImportResult printerImportResultFromJson(Map<String, dynamic> json) => PrinterImportResult(
      dryRun: json['dryRun'] as bool? ?? false,
      rows: listFromJson(json['rows'], printerImportRowFromJson),
    );
