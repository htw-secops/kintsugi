import 'dart:typed_data';

import '../../core/network/api_client.dart';
import '../../core/network/json_reader.dart';
import '../../domain/entities/printer.dart';
import '../../domain/repositories/repositories.dart';
import '../models/printer_mapper.dart';

/// Talks to `/api/admin/printers` and `/api/admin/printer-drivers` (`AdminPrintersController`,
/// `[RequireAdminSession]`).
///
/// Every write is documented to answer with the whole screen, `{printers, driverPackages}`. Each one
/// still falls back to a `GET` when the answer is not that shape, as `SoftwareRepositoryImpl` does,
/// because a screen left showing the state from before its own change is worse than one more round trip.
class PrinterRepositoryImpl implements PrinterRepository {
  const PrinterRepositoryImpl(this._api);

  final ApiClient _api;

  static const _base = '/api/admin/printers';
  static const _drivers = '/api/admin/printer-drivers';

  static String _printer(String id) => '$_base/${Uri.encodeComponent(id)}';

  Future<PrintersOverview> _overviewOr(Object? raw) async =>
      isPrintersOverviewJson(raw) ? printersOverviewFromJson(raw as Map<String, dynamic>) : read();

  @override
  Future<PrintersOverview> read() async =>
      printersOverviewFromJson(await _api.getJson(_base) as Map<String, dynamic>);

  @override
  Future<PrintersOverview> save(String? id, PrinterDraft draft) async => _overviewOr(id == null
      ? await _api.postJson(_base, body: draft.toJson())
      : await _api.putJson(_printer(id), body: draft.toJson()));

  @override
  Future<PrintersOverview> delete(String id) async => _overviewOr(await _api.deleteJson(_printer(id)));

  @override
  Future<List<PrinterHost>> hosts(String printerId) async =>
      listFromJson(await _api.getJson('${_printer(printerId)}/hosts'), printerHostFromJson);

  @override
  Future<List<HostPrinter>> forHost(String hostId) async =>
      listFromJson(await _api.getJson('$_base/hosts/${Uri.encodeComponent(hostId)}'), hostPrinterFromJson);

  /// `file` is the controller action's `IFormFile file` parameter: the name model binding reads.
  @override
  Future<PrintersOverview> uploadDriverPackage(String fileName, Uint8List bytes) async =>
      _overviewOr(await _api.postFile(_drivers, field: 'file', fileName: fileName, bytes: bytes));

  @override
  Future<PrintersOverview> deleteDriverPackage(String id) async =>
      _overviewOr(await _api.deleteJson('$_drivers/${Uri.encodeComponent(id)}'));

  @override
  Future<PrintersOverview> saveOfficeAddresses(List<String> addresses) async =>
      _overviewOr(await _api.putJson('$_base/office-addresses', body: {'addresses': addresses}));

  @override
  Future<PrinterImportResult> import({
    required String json,
    required List<String> hostNames,
    required bool dryRun,
  }) async {
    final raw = await _api.postJson('$_base/import', body: {'json': json, 'hostNames': hostNames, 'dryRun': dryRun});
    return printerImportResultFromJson(raw is Map<String, dynamic> ? raw : const {});
  }
}
