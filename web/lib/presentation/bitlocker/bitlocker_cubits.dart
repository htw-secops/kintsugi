import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/network/api_exception.dart';
import '../../domain/entities/bitlocker_key.dart';
import '../../domain/usecases/bitlocker_key_usecases.dart';

/// The shortest reason the server accepts (`BitLockerKeyRules.MinReasonLength`), checked here too so Reveal is not offered
/// for a reason the server would refuse.
const bitLockerMinReasonLength = 5;

/// The longest (`BitLockerKeyReveal.MaxReasonLength`).
const bitLockerMaxReasonLength = 500;

const _unreadable = "The server's answer could not be read.";

/// The reveal dialog's state. [revealed] holds the password, and this state lives only as long as the dialog: the cubit
/// is created by the dialog and closed with it, and nothing else keeps a copy (IP-1158).
class BitLockerRevealState extends Equatable {
  const BitLockerRevealState({this.busy = false, this.revealed, this.error});

  final bool busy;
  final RevealedBitLockerKey? revealed;
  final String? error;

  @override
  List<Object?> get props => [busy, revealed, error];
}

/// Reveals one key, once. A second reveal from the same dialog is not offered: the password is already on screen.
class BitLockerRevealCubit extends Cubit<BitLockerRevealState> {
  BitLockerRevealCubit(this._reveal, this.keyId) : super(const BitLockerRevealState());

  final RevealBitLockerKey _reveal;
  final String keyId;

  static bool reasonIsEnough(String reason) =>
      reason.trim().length >= bitLockerMinReasonLength && reason.trim().length <= bitLockerMaxReasonLength;

  Future<void> reveal(String reason) async {
    if (state.busy || state.revealed != null || !reasonIsEnough(reason)) return;
    emit(const BitLockerRevealState(busy: true));
    try {
      final revealed = await _reveal(keyId, reason.trim());
      if (!isClosed) emit(BitLockerRevealState(revealed: revealed));
    } on ApiException catch (error) {
      if (!isClosed) emit(BitLockerRevealState(error: error.message));
    } catch (_) {
      if (!isClosed) emit(const BitLockerRevealState(error: _unreadable));
    }
  }

  /// Drops the password before the cubit goes, so the last state a listener could read holds none.
  @override
  Future<void> close() {
    if (state.revealed != null) emit(const BitLockerRevealState());
    return super.close();
  }
}

/// The lookup's state: the last search and what it found.
class BitLockerLookupState extends Equatable {
  const BitLockerLookupState({this.busy = false, this.search, this.results, this.error});

  final bool busy;

  /// What [results] are the answer for.
  final String? search;
  final List<BitLockerKey>? results;
  final String? error;

  @override
  List<Object?> get props => [busy, search, results, error];
}

/// Finds keys by key ID (the 8 characters the recovery screen shows), serial number or hostname, removed hosts' too.
class BitLockerLookupCubit extends Cubit<BitLockerLookupState> {
  BitLockerLookupCubit(this._find) : super(const BitLockerLookupState());

  final FindBitLockerKeys _find;

  /// The server's floor (`FindBitLockerKeysQuery.MinSearchLength`).
  static const minSearchLength = 3;

  Future<void> search(String text) async {
    final search = text.trim();
    if (search.length < minSearchLength) {
      emit(const BitLockerLookupState(error: 'Type at least $minSearchLength characters of a key ID, serial number or hostname.'));
      return;
    }
    emit(BitLockerLookupState(busy: true, search: search, results: state.results));
    try {
      final results = await _find(search);
      if (!isClosed) emit(BitLockerLookupState(search: search, results: results));
    } on ApiException catch (error) {
      if (!isClosed) emit(BitLockerLookupState(search: search, error: error.message));
    } catch (_) {
      if (!isClosed) emit(BitLockerLookupState(search: search, error: _unreadable));
    }
  }

  /// Runs the last search again, after a reveal changed a row's "last revealed".
  Future<void> refresh() async {
    if (state.search case final last?) await search(last);
  }
}
