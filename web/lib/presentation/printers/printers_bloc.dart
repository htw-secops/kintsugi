import 'dart:typed_data';

import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/network/api_exception.dart';
import '../../domain/entities/printer.dart';
import '../../domain/usecases/printer_usecases.dart';

sealed class PrintersEvent extends Equatable {
  const PrintersEvent();

  @override
  List<Object?> get props => const [];
}

final class PrintersRequested extends PrintersEvent {
  const PrintersRequested({this.showSpinner = true});

  /// False for the Reload button: the tables are already on screen.
  final bool showSpinner;

  @override
  List<Object?> get props => [showSpinner];
}

/// Expands (or collapses) one printer's row to list its PCs. One at a time, so there is one list
/// loading and nothing to say which answer was whose.
final class PrinterRowToggled extends PrintersEvent {
  const PrinterRowToggled(this.id);

  final String id;

  @override
  List<Object?> get props => [id];
}

/// The add or edit dialog opened: clears the last save's refusal, so a dialog never opens showing
/// the errors of one that was cancelled.
final class PrinterEditorOpened extends PrintersEvent {
  const PrinterEditorOpened();
}

/// Adds a printer ([id] null) or changes one.
final class PrinterSaved extends PrintersEvent {
  const PrinterSaved(this.id, this.draft);

  final String? id;
  final PrinterDraft draft;

  @override
  List<Object?> get props => [id, draft];
}

final class PrinterDeleted extends PrintersEvent {
  const PrinterDeleted(this.id);

  final String id;

  @override
  List<Object?> get props => [id];
}

final class PrinterDriverUploaded extends PrintersEvent {
  const PrinterDriverUploaded(this.fileName, this.bytes);

  final String fileName;
  final Uint8List bytes;

  /// The bytes are left out: a 200 MB list compared element by element on every event would be the
  /// slowest thing on the screen, and a file name is enough to tell two uploads apart.
  @override
  List<Object?> get props => [fileName, bytes.length];
}

final class PrinterDriverDeleted extends PrintersEvent {
  const PrinterDriverDeleted(this.id);

  final String id;

  @override
  List<Object?> get props => [id];
}

final class PrinterOfficeAddressesSaved extends PrintersEvent {
  const PrinterOfficeAddressesSaved(this.addresses);

  final List<String> addresses;

  @override
  List<Object?> get props => [addresses];
}

/// The import dialog imported something: the screen re-reads, and says how many.
final class PrintersImported extends PrintersEvent {
  const PrintersImported(this.count);

  final int count;

  @override
  List<Object?> get props => [count];
}

/// The fields of `SavePrinterRequest` a validation error can name, lower-cased. FluentValidation keys
/// its errors by the command's property name (`DriverName`), and model binding by a JSON path
/// (`$.duplex`), so both are read case-insensitively and without the `$.`.
const printerFormFields = {
  'name',
  'address',
  'driverpackageid',
  'drivername',
  'color',
  'duplex',
  'paper',
  'secureprint',
  'replaces',
  'office',
  'networks',
  'networksactive',
  'hostnames',
};

/// The form field a server error key belongs to, or null when it names none of them.
String? printerFieldOf(String key) {
  var field = key.toLowerCase();
  if (field.startsWith(r'$.')) field = field.substring(2);
  // `Replaces[2]` and `HostNames[0]` belong to their list's box.
  final bracket = field.indexOf('[');
  if (bracket > 0) field = field.substring(0, bracket);
  return printerFormFields.contains(field) ? field : null;
}

class PrintersState extends Equatable {
  const PrintersState({
    this.loading = true,
    this.overview,
    this.busy = false,
    this.error,
    this.notice,
    this.expandedId,
    this.hosts,
    this.hostsLoading = false,
    this.hostsError,
    this.saveFieldErrors = const {},
    this.saveError,
    this.savedCount = 0,
  });

  final bool loading;

  /// Null until the first read answers.
  final PrintersOverview? overview;

  /// A write is in flight. One flag for the whole screen, because every write answers with the whole
  /// screen and two in flight would race to overwrite each other's answer.
  final bool busy;
  final String? error;
  final String? notice;

  final String? expandedId;

  /// The expanded printer's PCs; null while loading or when none is expanded.
  final List<PrinterHost>? hosts;
  final bool hostsLoading;
  final String? hostsError;

  /// The last save's refusal, by form field ([printerFieldOf]), for the open dialog to put under its
  /// boxes.
  final Map<String, List<String>> saveFieldErrors;

  /// The last save's refusal that names no field: a 409 (the name is taken), a 404 (the driver package
  /// was deleted meanwhile) or the rules' 400 (an address that is not one, a PC that is not a Windows PC).
  final String? saveError;

  /// Counts accepted saves. The dialog notes it when Save is pressed and closes when it moves, which
  /// is how it stays open, with its fields as typed, when the server refuses.
  final int savedCount;

  List<Printer> get printers => overview?.printers ?? const [];
  List<PrinterDriverPackage> get driverPackages => overview?.driverPackages ?? const [];
  List<String> get officeAddresses => overview?.officePublicAddresses ?? const [];

  PrintersState copyWith({
    bool? loading,
    PrintersOverview? overview,
    bool? busy,
    String? error,
    String? notice,
    String? expandedId,
    List<PrinterHost>? hosts,
    bool? hostsLoading,
    String? hostsError,
    Map<String, List<String>>? saveFieldErrors,
    String? saveError,
    int? savedCount,
    bool clearMessages = false,
    bool clearExpanded = false,
    bool clearHosts = false,
    bool clearSaveErrors = false,
  }) =>
      PrintersState(
        loading: loading ?? this.loading,
        overview: overview ?? this.overview,
        busy: busy ?? this.busy,
        error: clearMessages ? null : (error ?? this.error),
        notice: clearMessages ? null : (notice ?? this.notice),
        expandedId: clearExpanded ? null : (expandedId ?? this.expandedId),
        hosts: clearHosts || clearExpanded ? null : (hosts ?? this.hosts),
        hostsLoading: hostsLoading ?? this.hostsLoading,
        hostsError: clearHosts || clearExpanded ? null : (hostsError ?? this.hostsError),
        saveFieldErrors: clearSaveErrors ? const {} : (saveFieldErrors ?? this.saveFieldErrors),
        saveError: clearSaveErrors ? null : (saveError ?? this.saveError),
        savedCount: savedCount ?? this.savedCount,
      );

  @override
  List<Object?> get props => [
        loading,
        overview,
        busy,
        error,
        notice,
        expandedId,
        hosts,
        hostsLoading,
        hostsError,
        saveFieldErrors,
        saveError,
        savedCount,
      ];
}

/// The Printers screen.
///
/// No polling, like Software: a printer's counts move only as PCs check in, hourly, so there is a
/// Reload button.
class PrintersBloc extends Bloc<PrintersEvent, PrintersState> {
  PrintersBloc({
    required GetPrinters getPrinters,
    required SavePrinter savePrinter,
    required DeletePrinter deletePrinter,
    required GetPrinterHosts getPrinterHosts,
    required UploadPrinterDriverPackage uploadDriverPackage,
    required DeletePrinterDriverPackage deleteDriverPackage,
    required SaveOfficeAddresses saveOfficeAddresses,
  })  : _getPrinters = getPrinters,
        _savePrinter = savePrinter,
        _deletePrinter = deletePrinter,
        _getPrinterHosts = getPrinterHosts,
        _uploadDriverPackage = uploadDriverPackage,
        _deleteDriverPackage = deleteDriverPackage,
        _saveOfficeAddresses = saveOfficeAddresses,
        super(const PrintersState()) {
    on<PrintersRequested>(_onRequested);
    on<PrinterRowToggled>(_onToggled);
    on<PrinterEditorOpened>((_, emit) => emit(state.copyWith(clearSaveErrors: true)));
    on<PrinterSaved>(_onSaved);
    on<PrinterDeleted>((event, emit) async {
      final name = _nameOf(event.id);
      await _write(
        emit,
        () => _deletePrinter(event.id),
        'Deleted $name. Each PC that has it removes the queue at its next hourly check-in.',
        closeRow: state.expandedId == event.id,
      );
    });
    on<PrinterDriverUploaded>(
      (event, emit) => _write(
        emit,
        () => _uploadDriverPackage(event.fileName, event.bytes),
        'Added ${event.fileName} to the driver library.',
      ),
    );
    on<PrinterDriverDeleted>((event, emit) async {
      final matching = state.driverPackages.where((p) => p.id == event.id);
      final name = matching.isEmpty ? 'the package' : matching.first.fileName;
      await _write(emit, () => _deleteDriverPackage(event.id), 'Deleted $name from the driver library.');
    });
    on<PrinterOfficeAddressesSaved>(
      (event, emit) => _write(
        emit,
        () => _saveOfficeAddresses(event.addresses),
        event.addresses.isEmpty
            ? 'Cleared the office addresses. A printer\'s network now matches on the PC\'s own address alone.'
            : 'Saved the office addresses. PCs follow at their next hourly check-in.',
      ),
    );
    on<PrintersImported>((event, emit) async {
      await _onRequested(const PrintersRequested(showSpinner: false), emit);
      emit(state.copyWith(
        notice: 'Imported ${event.count} printer${event.count == 1 ? '' : 's'} with their networks switched off. '
            'Each reaches only the PCs on its list until you switch its network on.',
      ));
    });
  }

  final GetPrinters _getPrinters;
  final SavePrinter _savePrinter;
  final DeletePrinter _deletePrinter;
  final GetPrinterHosts _getPrinterHosts;
  final UploadPrinterDriverPackage _uploadDriverPackage;
  final DeletePrinterDriverPackage _deleteDriverPackage;
  final SaveOfficeAddresses _saveOfficeAddresses;

  String _nameOf(String id) {
    final matching = state.printers.where((p) => p.id == id);
    return matching.isEmpty ? 'the printer' : matching.first.name;
  }

  Future<void> _onRequested(PrintersRequested event, Emitter<PrintersState> emit) async {
    emit(state.copyWith(loading: event.showSpinner ? true : null, clearMessages: true));
    try {
      emit(state.copyWith(loading: false, overview: await _getPrinters()));
    } on ApiException catch (error) {
      emit(state.copyWith(loading: false, error: error.message));
    } catch (_) {
      // An answer the mapper cannot read must still clear `loading`, or the spinner never stops.
      emit(state.copyWith(loading: false, error: unreadablePrintersAnswer));
    }
    if (state.expandedId case final id?) await _loadHosts(id, emit);
  }

  Future<void> _onToggled(PrinterRowToggled event, Emitter<PrintersState> emit) async {
    if (state.expandedId == event.id) {
      emit(state.copyWith(clearExpanded: true));
      return;
    }
    emit(state.copyWith(expandedId: event.id, clearHosts: true));
    await _loadHosts(event.id, emit);
  }

  Future<void> _loadHosts(String id, Emitter<PrintersState> emit) async {
    emit(state.copyWith(hostsLoading: true));
    // An answer for a row since closed, or since swapped for another, is dropped.
    bool current() => state.expandedId == id;
    try {
      final hosts = await _getPrinterHosts(id);
      if (current()) emit(state.copyWith(hostsLoading: false, hosts: hosts));
    } on ApiException catch (error) {
      if (current()) emit(state.copyWith(hostsLoading: false, hostsError: error.message));
    } catch (_) {
      if (current()) emit(state.copyWith(hostsLoading: false, hostsError: unreadablePrintersAnswer));
    }
  }

  Future<void> _onSaved(PrinterSaved event, Emitter<PrintersState> emit) async {
    emit(state.copyWith(busy: true, clearMessages: true, clearSaveErrors: true));
    try {
      final overview = await _savePrinter(event.id, event.draft);
      emit(state.copyWith(
        busy: false,
        loading: false,
        overview: overview,
        savedCount: state.savedCount + 1,
        notice: event.id == null
            ? 'Added ${event.draft.name}. PCs pick it up at their next hourly check-in.'
            : 'Saved ${event.draft.name}. PCs that have it follow at their next hourly check-in.',
      ));
    } on ApiException catch (error) {
      final byField = <String, List<String>>{};
      final elsewhere = <String>[];
      for (final MapEntry(:key, :value) in error.validationErrors.entries) {
        final field = printerFieldOf(key);
        if (field == null) {
          elsewhere.addAll(value);
        } else {
          (byField[field] ??= []).addAll(value);
        }
      }
      emit(state.copyWith(
        busy: false,
        saveFieldErrors: byField,
        saveError: byField.isEmpty ? error.message : (elsewhere.isEmpty ? null : elsewhere.join(' ')),
      ));
    } catch (_) {
      emit(state.copyWith(busy: false, saveError: unreadablePrintersAnswer));
    }
    if (state.expandedId case final id? when event.id == id) await _loadHosts(id, emit);
  }

  /// Runs one write and adopts the screen it answers with.
  Future<void> _write(
    Emitter<PrintersState> emit,
    Future<PrintersOverview> Function() action,
    String notice, {
    bool closeRow = false,
  }) async {
    emit(state.copyWith(busy: true, clearMessages: true));
    try {
      final overview = await action();
      emit(state.copyWith(busy: false, loading: false, overview: overview, notice: notice, clearExpanded: closeRow));
    } on ApiException catch (error) {
      // A driver package still in use answers 409 naming the printers that use it, which is the
      // message to show as it is.
      emit(state.copyWith(busy: false, error: error.message));
    } catch (_) {
      emit(state.copyWith(busy: false, error: unreadablePrintersAnswer));
    }
  }
}

/// Shown when the server answered but not in a shape the mapper accepts.
const unreadablePrintersAnswer = "The server's answer could not be read. Press Reload.";
