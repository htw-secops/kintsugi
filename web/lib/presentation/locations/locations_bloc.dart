import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/bloc/polling.dart';
import '../../core/network/api_exception.dart';
import '../../domain/entities/location.dart';
import '../../domain/usecases/location_usecases.dart';

sealed class LocationsEvent extends Equatable {
  const LocationsEvent();

  @override
  List<Object?> get props => const [];
}

/// Reads the latest pin per host. Sent on load and by the 60 s poll.
final class LocationsRequested extends LocationsEvent {
  const LocationsRequested();
}

/// A marker was tapped (null closes the panel).
final class LocationsHostSelected extends LocationsEvent {
  const LocationsHostSelected(this.hostId);

  final String? hostId;

  @override
  List<Object?> get props => [hostId];
}

/// Opens one host's history for [day] (a local date; today when null).
final class LocationsHistoryOpened extends LocationsEvent {
  const LocationsHistoryOpened(this.hostId, {this.day});

  final String hostId;
  final DateTime? day;

  @override
  List<Object?> get props => [hostId, day];
}

/// Back to the fleet view.
final class LocationsHistoryClosed extends LocationsEvent {
  const LocationsHistoryClosed();
}

class LocationsState extends Equatable {
  const LocationsState({
    this.loading = true,
    this.error,
    this.pins = const [],
    this.retentionDays = 30,
    this.selectedHostId,
    this.historyHostId,
    this.historyDay,
    this.history = const [],
    this.historyLoading = false,
    this.historyError,
  });

  /// True until the first read answers; a poll never sets it, so the map does not flash.
  final bool loading;
  final String? error;
  final List<LatestHostLocation> pins;
  final int retentionDays;
  final String? selectedHostId;

  /// Set while one host's history is showing.
  final String? historyHostId;

  /// The local calendar day being shown.
  final DateTime? historyDay;
  final List<LocationReading> history;
  final bool historyLoading;
  final String? historyError;

  bool get inHistory => historyHostId != null;

  LatestHostLocation? pinFor(String? hostId) {
    for (final pin in pins) {
      if (pin.hostId == hostId) return pin;
    }
    return null;
  }

  LocationsState copyWith({
    bool? loading,
    String? error,
    bool clearError = false,
    List<LatestHostLocation>? pins,
    int? retentionDays,
    String? selectedHostId,
    bool clearSelected = false,
    String? historyHostId,
    DateTime? historyDay,
    bool clearHistory = false,
    List<LocationReading>? history,
    bool? historyLoading,
    String? historyError,
    bool clearHistoryError = false,
  }) =>
      LocationsState(
        loading: loading ?? this.loading,
        error: clearError ? null : error ?? this.error,
        pins: pins ?? this.pins,
        retentionDays: retentionDays ?? this.retentionDays,
        selectedHostId: clearSelected ? null : selectedHostId ?? this.selectedHostId,
        historyHostId: clearHistory ? null : historyHostId ?? this.historyHostId,
        historyDay: clearHistory ? null : historyDay ?? this.historyDay,
        history: clearHistory ? const [] : history ?? this.history,
        historyLoading: historyLoading ?? this.historyLoading,
        historyError: clearHistory || clearHistoryError ? null : historyError ?? this.historyError,
      );

  @override
  List<Object?> get props => [
        loading,
        error,
        pins,
        retentionDays,
        selectedHostId,
        historyHostId,
        historyDay,
        history,
        historyLoading,
        historyError,
      ];
}

/// The Locations map's state: the latest pin per host (refreshed every 60 s by the house polling pattern), the open panel, and
/// one host's history for a day. [initialHostId] is the `/locations?host=<id>` deep link: it opens straight into that host's
/// history for today.
class LocationsBloc extends Bloc<LocationsEvent, LocationsState> with Polling<LocationsEvent, LocationsState> {
  LocationsBloc({
    required GetLatestLocations getLatest,
    required GetHostLocationHistory getHistory,
    required GetLocationSettings getSettings,
    String? initialHostId,
    Duration pollInterval = const Duration(seconds: 60),
    DateTime Function() clock = DateTime.now,
  })  : _getLatest = getLatest,
        _getHistory = getHistory,
        _getSettings = getSettings,
        _clock = clock,
        super(const LocationsState()) {
    on<LocationsRequested>(_onRequested);
    on<LocationsHostSelected>((event, emit) =>
        emit(event.hostId == null ? state.copyWith(clearSelected: true) : state.copyWith(selectedHostId: event.hostId)));
    on<LocationsHistoryOpened>(_onHistoryOpened);
    on<LocationsHistoryClosed>((_, emit) => emit(state.copyWith(clearHistory: true)));
    add(const LocationsRequested());
    if (initialHostId != null) add(LocationsHistoryOpened(initialHostId));
    startPolling(pollInterval, const LocationsRequested());
  }

  final GetLatestLocations _getLatest;
  final GetHostLocationHistory _getHistory;
  final GetLocationSettings _getSettings;
  final DateTime Function() _clock;
  bool _settingsRead = false;

  /// The span [from, to) in UTC covering the local calendar day of [day].
  static (DateTime, DateTime) dayRange(DateTime day) =>
      (DateTime(day.year, day.month, day.day).toUtc(), DateTime(day.year, day.month, day.day + 1).toUtc());

  Future<void> _onRequested(LocationsRequested event, Emitter<LocationsState> emit) async {
    try {
      var retention = state.retentionDays;
      if (!_settingsRead) {
        // Only for the date picker's window; a failure leaves the 30-day default rather than blanking the map.
        try {
          retention = (await _getSettings()).retentionDays;
          _settingsRead = true;
        } on ApiException {
          // keep the default
        }
      }
      // Awaited before `state` is read: a receiver is evaluated ahead of its arguments, so `state.copyWith(pins: await ...)`
      // would write back a state from before the await and undo a history opened while the poll was in flight.
      final pins = await _getLatest();
      emit(state.copyWith(pins: pins, retentionDays: retention, loading: false, clearError: true));
    } on ApiException catch (error) {
      emit(state.copyWith(loading: false, error: error.message));
    }
  }

  Future<void> _onHistoryOpened(LocationsHistoryOpened event, Emitter<LocationsState> emit) async {
    final now = _clock();
    final day = event.day ?? now;
    emit(state.copyWith(
      historyHostId: event.hostId,
      historyDay: DateTime(day.year, day.month, day.day),
      history: const [],
      historyLoading: true,
      clearHistoryError: true,
      selectedHostId: event.hostId,
    ));
    final (from, to) = dayRange(day);
    try {
      final readings = await _getHistory(event.hostId, from, to);
      // A newer open (another day or host) answered meanwhile: this answer is stale.
      if (state.historyHostId != event.hostId || state.historyDay != DateTime(day.year, day.month, day.day)) return;
      emit(state.copyWith(history: readings, historyLoading: false));
    } on ApiException catch (error) {
      if (state.historyHostId != event.hostId) return;
      emit(state.copyWith(historyLoading: false, historyError: error.message));
    }
  }
}
