/// The Printers screen's shapes: office printers Kintsugi puts on Windows PCs (IP-1089). Mirrors
/// `Kintsugi.Application/Printers/PrinterDtos.cs` by hand — see `.claude/rules/hand-mirrored-dtos.md`.
///
/// The four enums cross the wire as **names** (`JsonStringEnumConverter` on the server), so they live
/// here rather than in `enums.dart`, whose declaration order is load-bearing for the ordinal enums.
/// Reordering these is safe; renaming a [wireName] is not: `PrinterDuplex` and `PrinterSecurePrint`
/// are part of the text a printer's signature covers, so the server would refuse a name it does not
/// know rather than sign it.
library;

import 'package:equatable/equatable.dart';

/// A queue's default two-sided setting. The names are Windows' own `Set-PrintConfiguration
/// -DuplexingMode` values.
enum PrinterDuplex {
  oneSided('OneSided', 'One-sided'),
  twoSidedLongEdge('TwoSidedLongEdge', 'Two-sided, long edge'),
  twoSidedShortEdge('TwoSidedShortEdge', 'Two-sided, short edge');

  const PrinterDuplex(this.wireName, this.label);

  final String wireName;
  final String label;
}

/// Whether the queue holds jobs at the device until the person releases them, and which maker's
/// driver says so. Canon is a driver switch. Fujifilm is the Job Type in the print defaults, plus
/// each person's User ID, which the agent fills with their name.
enum PrinterSecurePrint {
  none('None', 'Off'),
  canon('Canon', 'Canon (SecurePrintEnable)'),
  fujifilm('Fujifilm', 'Fujifilm (fills each person\'s User ID)');

  const PrinterSecurePrint(this.wireName, this.label);

  final String wireName;
  final String label;
}

/// What a PC last said about one printer. A PC that has not reported yet has no state at all (null),
/// which the screen calls pending.
enum PrinterInstallState {
  installed('Installed', 'Installed', 'up-to-date'),
  failed('Failed', 'Failed', 'patch-failed');

  const PrinterInstallState(this.wireName, this.label, this.statusKey);

  final String wireName;
  final String label;
  final String statusKey;
}

/// Why a PC gets a printer: its office network, the printer's list of PCs, or having had it before
/// (a laptop keeps a visited office's printer, as the NinjaOne script left it).
enum PrinterMatch {
  network('Network', 'Network'),
  list('List', 'On the list'),
  kept('Kept', 'Kept');

  const PrinterMatch(this.wireName, this.label);

  final String wireName;
  final String label;
}

/// The paper sizes the server sets (`Printer.PaperSizes`). The server is the one that refuses
/// anything else; this list only fills the dropdown.
const printerPaperSizes = ['A4', 'A3', 'A5', 'Letter', 'Legal'];

/// The largest driver package the server takes (`PrinterDriverPackage.MaxBytes`, 200 MB), checked
/// here so a bigger file is refused before it is read into the browser.
const printerDriverPackageMaxBytes = 200 * 1000 * 1000;

/// The largest NinjaOne file the import takes (`ImportPrintersCommandValidator.MaxJsonLength`).
const printerImportMaxBytes = 1000000;

/// The whole Printers screen. Every write answers with it. Mirrors `PrintersScreenDto`.
class PrintersOverview extends Equatable {
  const PrintersOverview({this.printers = const [], this.driverPackages = const [], this.officePublicAddresses = const []});

  final List<Printer> printers;
  final List<PrinterDriverPackage> driverPackages;

  /// HTW's own internet addresses (`PrinterSettings`). A printer's network matches a PC only while it
  /// checks in from one of them; empty, the network alone decides.
  final List<String> officePublicAddresses;

  @override
  List<Object?> get props => [printers, driverPackages, officePublicAddresses];
}

/// One printer. Mirrors `PrinterDto`.
class Printer extends Equatable {
  const Printer({
    required this.id,
    required this.name,
    required this.address,
    required this.driverPackageId,
    this.driverPackageFileName = '',
    required this.driverName,
    this.color = false,
    this.duplex,
    this.paper = 'A4',
    this.securePrint,
    this.replaces = const [],
    this.office,
    this.networks = const [],
    this.networksActive = false,
    this.assignedHostNames = const [],
    this.appliesTo = 0,
    this.installed = 0,
    this.failed = 0,
    this.createdAtUtc,
    this.updatedAtUtc,
    this.updatedBy,
    this.printDefaults,
  });

  final String id;
  final String name;
  final String address;
  final String driverPackageId;
  final String driverPackageFileName;
  final String driverName;
  final bool color;

  /// Null when the server sent a name this client does not know: the edit dialog then makes the
  /// administrator choose, rather than saving a guess.
  final PrinterDuplex? duplex;
  final String paper;
  final PrinterSecurePrint? securePrint;
  final List<String> replaces;
  final String? office;
  final List<String> networks;
  final bool networksActive;
  final List<String> assignedHostNames;

  /// Windows PCs the printer is served to now.
  final int appliesTo;
  final int installed;
  final int failed;
  final DateTime? createdAtUtc;
  final DateTime? updatedAtUtc;
  final String? updatedBy;

  /// A print ticket captured from a queue set up by hand, applied in place of [duplex], [paper] and
  /// [color]; null for none.
  final String? printDefaults;

  /// The PCs it is served to that have not reported it either way yet.
  int get pending {
    final rest = appliesTo - installed - failed;
    return rest < 0 ? 0 : rest;
  }

  @override
  List<Object?> get props => [
        id,
        name,
        address,
        driverPackageId,
        driverPackageFileName,
        driverName,
        color,
        duplex,
        paper,
        securePrint,
        replaces,
        office,
        networks,
        networksActive,
        assignedHostNames,
        appliesTo,
        installed,
        failed,
        createdAtUtc,
        updatedAtUtc,
        updatedBy,
        printDefaults,
      ];
}

/// One zip in the driver library. Mirrors `PrinterDriverPackageDto`.
class PrinterDriverPackage extends Equatable {
  const PrinterDriverPackage({
    required this.id,
    required this.fileName,
    this.sha256 = '',
    this.sizeBytes = 0,
    this.uploadedBy,
    this.uploadedUtc,
    this.usedBy = 0,
  });

  final String id;
  final String fileName;
  final String sha256;
  final int sizeBytes;
  final String? uploadedBy;
  final DateTime? uploadedUtc;

  /// How many printers use it. The server refuses to delete a package while any do.
  final int usedBy;

  @override
  List<Object?> get props => [id, fileName, sha256, sizeBytes, uploadedBy, uploadedUtc, usedBy];
}

/// What a printer's add or edit dialog sends: `SavePrinterRequest`. The PCs go by host name, which
/// the server resolves all or nothing.
class PrinterDraft extends Equatable {
  const PrinterDraft({
    required this.name,
    required this.address,
    required this.driverPackageId,
    required this.driverName,
    required this.color,
    required this.duplex,
    required this.paper,
    required this.securePrint,
    this.replaces = const [],
    this.office,
    this.networks = const [],
    this.networksActive = false,
    this.hostNames = const [],
    this.printDefaults,
  });

  final String name;
  final String address;
  final String driverPackageId;
  final String driverName;
  final bool color;
  final PrinterDuplex duplex;
  final String paper;
  final PrinterSecurePrint securePrint;
  final List<String> replaces;
  final String? office;
  final List<String> networks;
  final bool networksActive;
  final List<String> hostNames;
  final String? printDefaults;

  Map<String, dynamic> toJson() => {
        'name': name,
        'address': address,
        'driverPackageId': driverPackageId,
        'driverName': driverName,
        'color': color,
        'duplex': duplex.wireName,
        'paper': paper,
        'securePrint': securePrint.wireName,
        'replaces': replaces,
        'office': office,
        'networks': networks,
        'networksActive': networksActive,
        'hostNames': hostNames,
        'printDefaults': printDefaults,
      };

  @override
  List<Object?> get props => [
        name,
        address,
        driverPackageId,
        driverName,
        color,
        duplex,
        paper,
        securePrint,
        replaces,
        office,
        networks,
        networksActive,
        hostNames,
        printDefaults,
      ];
}

/// One PC a printer is served to. Mirrors `PrinterHostDto`.
class PrinterHost extends Equatable {
  const PrinterHost({
    required this.hostId,
    required this.hostname,
    this.ipAddress,
    this.match,
    this.state,
    this.detail,
    this.reportedUtc,
  });

  final String hostId;
  final String hostname;
  final String? ipAddress;
  final PrinterMatch? match;

  /// Null: not reported yet.
  final PrinterInstallState? state;
  final String? detail;
  final DateTime? reportedUtc;

  @override
  List<Object?> get props => [hostId, hostname, ipAddress, match, state, detail, reportedUtc];
}

/// One printer on the host page's Printers panel. Mirrors `HostPrinterDto`.
class HostPrinter extends Equatable {
  const HostPrinter({
    required this.printerId,
    required this.name,
    this.office,
    this.match,
    this.isDefault = false,
    this.state,
    this.detail,
    this.reportedUtc,
  });

  final String printerId;
  final String name;
  final String? office;
  final PrinterMatch? match;
  final bool isDefault;
  final PrinterInstallState? state;
  final String? detail;
  final DateTime? reportedUtc;

  @override
  List<Object?> get props => [printerId, name, office, match, isDefault, state, detail, reportedUtc];
}

/// What the NinjaOne import did, or would do on a dry run. Mirrors `PrinterImportDto`.
class PrinterImportResult extends Equatable {
  const PrinterImportResult({required this.dryRun, this.rows = const []});

  final bool dryRun;
  final List<PrinterImportRow> rows;

  int get importable => rows.where((r) => r.skipped == null).length;

  @override
  List<Object?> get props => [dryRun, rows];
}

/// One printer in the file. [skipped] is why it was not (or would not be) imported; null when it was.
class PrinterImportRow extends Equatable {
  const PrinterImportRow({required this.name, this.office, this.network, this.driverPackage, this.skipped});

  final String name;
  final String? office;
  final String? network;
  final String? driverPackage;
  final String? skipped;

  @override
  List<Object?> get props => [name, office, network, driverPackage, skipped];
}
