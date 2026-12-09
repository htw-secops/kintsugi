import 'dart:typed_data';

import '../entities/printer.dart';
import '../repositories/repositories.dart';

/// Every printer with its counts, and the driver library.
class GetPrinters {
  const GetPrinters(this._repository);

  final PrinterRepository _repository;

  Future<PrintersOverview> call() => _repository.read();
}

/// Adds a printer (no id) or changes one. Saving is what signs it on the server.
class SavePrinter {
  const SavePrinter(this._repository);

  final PrinterRepository _repository;

  Future<PrintersOverview> call(String? id, PrinterDraft draft) => _repository.save(id, draft);
}

/// Deletes a printer. Every PC that has it removes the queue at its next check-in.
class DeletePrinter {
  const DeletePrinter(this._repository);

  final PrinterRepository _repository;

  Future<PrintersOverview> call(String id) => _repository.delete(id);
}

/// The PCs one printer is served to.
class GetPrinterHosts {
  const GetPrinterHosts(this._repository);

  final PrinterRepository _repository;

  Future<List<PrinterHost>> call(String printerId) => _repository.hosts(printerId);
}

/// The printers one PC gets, for the host page.
class GetHostPrinters {
  const GetHostPrinters(this._repository);

  final PrinterRepository _repository;

  Future<List<HostPrinter>> call(String hostId) => _repository.forHost(hostId);
}

/// Adds a driver package zip to the library.
class UploadPrinterDriverPackage {
  const UploadPrinterDriverPackage(this._repository);

  final PrinterRepository _repository;

  Future<PrintersOverview> call(String fileName, Uint8List bytes) => _repository.uploadDriverPackage(fileName, bytes);
}

/// Deletes a driver package no printer uses.
class DeletePrinterDriverPackage {
  const DeletePrinterDriverPackage(this._repository);

  final PrinterRepository _repository;

  Future<PrintersOverview> call(String id) => _repository.deleteDriverPackage(id);
}

/// Replaces HTW's own internet addresses, which a PC must check in from for a printer's network to match.
class SaveOfficeAddresses {
  const SaveOfficeAddresses(this._repository);

  final PrinterRepository _repository;

  Future<PrintersOverview> call(List<String> addresses) => _repository.saveOfficeAddresses(addresses);
}

/// Imports NinjaOne's `printer-config.json`, or dry-runs it.
class ImportPrinters {
  const ImportPrinters(this._repository);

  final PrinterRepository _repository;

  Future<PrinterImportResult> call({required String json, required List<String> hostNames, required bool dryRun}) =>
      _repository.import(json: json, hostNames: hostNames, dryRun: dryRun);
}
