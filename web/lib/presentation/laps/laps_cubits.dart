import 'dart:async';

import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/network/api_exception.dart';
import '../../domain/entities/laps.dart';
import '../../domain/usecases/laps_usecases.dart';
import '../settings/settings_state.dart';

/// The shortest reason the server accepts (`LapsRules.MinReasonLength`), checked here too so Reveal is not offered for a
/// reason the server would refuse.
const lapsMinReasonLength = 5;

/// The longest (`LapsRules.MaxReasonLength`).
const lapsMaxReasonLength = 500;

const _unreadable = "The server's answer could not be read.";

/// Groups [password] in fours for reading aloud or typing: `abcd efgh`. The copy button copies the original.
String groupPassword(String password) {
  final groups = <String>[];
  for (var i = 0; i < password.length; i += 4) {
    groups.add(password.substring(i, i + 4 > password.length ? password.length : i + 4));
  }
  return groups.join(' ');
}

/// The reveal dialog's state. [revealed] holds the password, and this state lives only as long as the dialog: the cubit is
/// created by the dialog and closed with it. Nothing else keeps a copy, and nothing polls it (IP-1272).
class LocalAdminRevealState extends Equatable {
  const LocalAdminRevealState({this.busy = false, this.revealed, this.error});

  final bool busy;
  final RevealedLocalAdminPassword? revealed;
  final String? error;

  @override
  List<Object?> get props => [busy, revealed, error];
}

class LocalAdminRevealCubit extends Cubit<LocalAdminRevealState> {
  LocalAdminRevealCubit(this._reveal, this.passwordId) : super(const LocalAdminRevealState());

  final RevealLocalAdminPassword _reveal;
  /// The escrow row (`LocalAdminPasswordDto.Id`).
  final String passwordId;

  static bool reasonIsEnough(String reason) =>
      reason.trim().length >= lapsMinReasonLength && reason.trim().length <= lapsMaxReasonLength;

  Future<void> reveal(String reason) async {
    if (state.busy || state.revealed != null || !reasonIsEnough(reason)) return;
    emit(const LocalAdminRevealState(busy: true));
    try {
      final revealed = await _reveal(passwordId, reason.trim());
      if (!isClosed) emit(LocalAdminRevealState(revealed: revealed));
    } on ApiException catch (error) {
      if (!isClosed) emit(LocalAdminRevealState(error: error.message));
    } catch (_) {
      if (!isClosed) emit(const LocalAdminRevealState(error: _unreadable));
    }
  }

  /// Drops the password, as when the dialog hides it again after its minute.
  void forget() {
    if (state.revealed != null && !isClosed) emit(const LocalAdminRevealState());
  }

  /// Drops the password before the cubit goes, so the last state a listener could read holds none.
  @override
  Future<void> close() {
    forget();
    return super.close();
  }
}

/// The fleet screen's state.
class LocalAdminFleetState extends Equatable {
  const LocalAdminFleetState({this.loading = true, this.rows = const [], this.error});

  final bool loading;
  final List<HostLocalAdmin> rows;
  final String? error;

  @override
  List<Object?> get props => [loading, rows, error];
}

class LocalAdminFleetCubit extends Cubit<LocalAdminFleetState> {
  LocalAdminFleetCubit(this._fleet) : super(const LocalAdminFleetState());

  final GetLocalAdminFleet _fleet;

  Future<void> load() async {
    emit(LocalAdminFleetState(rows: state.rows));
    try {
      final rows = await _fleet();
      if (!isClosed) emit(LocalAdminFleetState(loading: false, rows: rows));
    } on ApiException catch (error) {
      if (!isClosed) emit(LocalAdminFleetState(loading: false, rows: state.rows, error: error.message));
    } catch (_) {
      if (!isClosed) emit(LocalAdminFleetState(loading: false, rows: state.rows, error: _unreadable));
    }
  }
}

/// The settings form's state, in the shape every settings screen shares.
class LapsSettingsCubit extends Cubit<SettingsState<LapsSettings>> {
  LapsSettingsCubit(this._get, this._update) : super(const SettingsState());

  final GetLapsSettings _get;
  final UpdateLapsSettings _update;

  Future<void> load() async {
    emit(state.copyWith(loading: true, clearError: true));
    try {
      final value = await _get();
      if (!isClosed) emit(state.copyWith(value: value, loading: false));
    } on ApiException catch (error) {
      if (!isClosed) emit(state.copyWith(loading: false, error: error.message));
    }
  }

  void edited() => emit(state.copyWith(saved: false, clearError: true, fieldErrors: const {}));

  Future<void> save(LapsSettings settings) async {
    emit(state.copyWith(saving: true, saved: false, clearError: true, fieldErrors: const {}));
    try {
      final value = await _update(settings);
      if (!isClosed) emit(state.copyWith(value: value, saving: false, saved: true));
    } on ApiException catch (error) {
      if (!isClosed) {
        emit(state.copyWith(
          saving: false,
          error: error.validationErrors.isEmpty ? error.message : null,
          fieldErrors: error.validationErrors,
        ));
      }
    }
  }
}

/// How long a revealed password stays on screen before the dialog hides it again.
const lapsPasswordVisibleFor = Duration(seconds: 60);

/// A one-shot timer the dialog restarts each time the password is shown.
class HideTimer {
  Timer? _timer;

  void start(void Function() onElapsed) {
    _timer?.cancel();
    _timer = Timer(lapsPasswordVisibleFor, onElapsed);
  }

  void cancel() => _timer?.cancel();
}

/// The lookup's state: the last search and what it found. Rows, never passwords.
class LocalAdminLookupState extends Equatable {
  const LocalAdminLookupState({this.busy = false, this.search, this.results, this.error});

  final bool busy;
  final String? search;
  final List<LocalAdminPassword>? results;
  final String? error;

  @override
  List<Object?> get props => [busy, search, results, error];
}

/// Finds escrowed passwords by serial number or hostname, removed hosts' too (the server's floor is
/// `LapsRules.MinSearchLength`).
class LocalAdminLookupCubit extends Cubit<LocalAdminLookupState> {
  LocalAdminLookupCubit(this._find) : super(const LocalAdminLookupState());

  final FindLocalAdminPasswords _find;

  static const minSearchLength = 3;

  Future<void> search(String text) async {
    final search = text.trim();
    if (search.length < minSearchLength) {
      emit(const LocalAdminLookupState(error: 'Type at least $minSearchLength characters of a serial number or hostname.'));
      return;
    }
    emit(LocalAdminLookupState(busy: true, search: search, results: state.results));
    try {
      final results = await _find(search);
      if (!isClosed) emit(LocalAdminLookupState(search: search, results: results));
    } on ApiException catch (error) {
      if (!isClosed) emit(LocalAdminLookupState(search: search, error: error.message));
    } catch (_) {
      if (!isClosed) emit(LocalAdminLookupState(search: search, error: _unreadable));
    }
  }
}
