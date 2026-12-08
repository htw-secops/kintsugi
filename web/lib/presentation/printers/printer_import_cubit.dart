import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/network/api_exception.dart';
import '../../domain/entities/printer.dart';
import '../../domain/usecases/printer_usecases.dart';
import 'printers_bloc.dart' show unreadablePrintersAnswer;

class PrinterImportState extends Equatable {
  const PrinterImportState({this.running = false, this.result, this.resultFor, this.error});

  final bool running;

  /// The last answer, a dry run's or the import's.
  final PrinterImportResult? result;

  /// The file and test PCs [result] is the answer for, so a dry run stops counting the moment either
  /// is edited: Import must import what the dry run showed, not something typed since.
  final PrinterImportInput? resultFor;
  final String? error;

  /// Whether the import itself has run; the dialog then only offers Close.
  bool get imported => result != null && !result!.dryRun;

  /// Whether [input] may be imported: a dry run of exactly it said at least one printer would come in.
  bool canImport(PrinterImportInput input) =>
      !running && result != null && result!.dryRun && resultFor == input && result!.importable > 0;

  @override
  List<Object?> get props => [running, result, resultFor, error];
}

/// The file and the test PCs, as the import sends them.
class PrinterImportInput extends Equatable {
  PrinterImportInput({required String json, required String hostNames})
      : json = json.trim(),
        hostNames = [
          for (final line in hostNames.split(RegExp(r'[\n,]')))
            if (line.trim().isNotEmpty) line.trim(),
        ];

  final String json;
  final List<String> hostNames;

  bool get isEmpty => json.isEmpty;

  @override
  List<Object?> get props => [json, hostNames];
}

/// The import dialog's state: dry run first, then the import, which the server answers with the same
/// rows. Nothing here touches the Printers screen; the dialog tells it to reload once the import ran.
class PrinterImportCubit extends Cubit<PrinterImportState> {
  PrinterImportCubit(this._import) : super(const PrinterImportState());

  final ImportPrinters _import;

  Future<void> dryRun(PrinterImportInput input) => _run(input, dryRun: true);

  Future<void> import(PrinterImportInput input) async {
    if (!state.canImport(input)) return;
    await _run(input, dryRun: false);
  }

  Future<void> _run(PrinterImportInput input, {required bool dryRun}) async {
    emit(PrinterImportState(running: true, result: state.result, resultFor: state.resultFor));
    try {
      final result = await _import(json: input.json, hostNames: input.hostNames, dryRun: dryRun);
      emit(PrinterImportState(result: result, resultFor: input));
    } on ApiException catch (error) {
      // Not JSON, no "printers" list, or a test PC that is not a Windows PC: nothing was imported, and
      // the dry run before it no longer stands.
      emit(PrinterImportState(error: error.message));
    } catch (_) {
      emit(const PrinterImportState(error: unreadablePrintersAnswer));
    }
  }
}
