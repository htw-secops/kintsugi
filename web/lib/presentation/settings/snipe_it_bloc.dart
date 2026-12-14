import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/bloc/polling.dart';
import '../../core/network/api_exception.dart';
import '../../domain/entities/snipe_it.dart';
import '../../domain/usecases/snipe_it_usecases.dart';
import 'settings_state.dart';

sealed class SnipeItEvent extends Equatable {
  const SnipeItEvent();

  @override
  List<Object?> get props => const [];
}

/// Reads the settings, the last run and the sync status; also "Refresh Status".
final class SnipeItRequested extends SnipeItEvent {
  const SnipeItRequested();
}

final class SnipeItSaveRequested extends SnipeItEvent {
  const SnipeItSaveRequested(this.update);

  final SnipeItSettingsUpdate update;

  // SnipeItSettingsUpdate leaves the token out of its own props, so it never reaches a log or a test failure.
  @override
  List<Object?> get props => [update];
}

final class SnipeItEdited extends SnipeItEvent {
  const SnipeItEdited();
}

/// Reads Snipe's fields, statuses, categories and fieldsets for the pickers. Asked for, not automatic: it spends the
/// token against Snipe, and a page left open should not do that on every load.
final class SnipeItOptionsRequested extends SnipeItEvent {
  const SnipeItOptionsRequested();
}

final class SnipeItSyncRequested extends SnipeItEvent {
  const SnipeItSyncRequested();
}

final class SnipeItSyncStatusRequested extends SnipeItEvent {
  const SnipeItSyncStatusRequested();
}

final class SnipeItAllowNextRunRequested extends SnipeItEvent {
  const SnipeItAllowNextRunRequested();
}

/// Sends a bulk paste of office networks to the server to be read (IP-1137). Nothing is saved: the form adds what was
/// taken to its table when [SnipeItState.paste] arrives.
final class SnipeItOfficeNetworksPasted extends SnipeItEvent {
  const SnipeItOfficeNetworksPasted(this.text);

  final String text;

  @override
  List<Object?> get props => [text];
}

class SnipeItState extends Equatable {
  const SnipeItState({
    this.settings = const SettingsState<SnipeItSettings>(),
    this.options,
    this.optionsLoading = false,
    this.optionsError,
    this.sync = const SnipeItSyncStatus.unknown(),
    this.syncError,
    this.paste,
    this.pasteCount = 0,
    this.pasting = false,
    this.pasteError,
  });

  final SettingsState<SnipeItSettings> settings;
  final SnipeItOptions? options;
  final bool optionsLoading;
  final String? optionsError;
  final SnipeItSyncStatus sync;

  /// A failure starting a sync or arming the breaker override, including the 409 for a run already in flight. Kept
  /// apart from the settings error so it does not read as a failed save.
  final String? syncError;

  /// The last paste the server read, and how many have been read, so the form adds each answer once.
  final SnipeItOfficeNetworkPaste? paste;
  final int pasteCount;
  final bool pasting;
  final String? pasteError;

  SnipeItState copyWith({
    SettingsState<SnipeItSettings>? settings,
    SnipeItOptions? options,
    bool? optionsLoading,
    String? optionsError,
    bool clearOptionsError = false,
    SnipeItSyncStatus? sync,
    String? syncError,
    bool clearSyncError = false,
    SnipeItOfficeNetworkPaste? paste,
    int? pasteCount,
    bool? pasting,
    String? pasteError,
    bool clearPasteError = false,
  }) =>
      SnipeItState(
        settings: settings ?? this.settings,
        options: options ?? this.options,
        optionsLoading: optionsLoading ?? this.optionsLoading,
        optionsError: clearOptionsError ? null : (optionsError ?? this.optionsError),
        sync: sync ?? this.sync,
        syncError: clearSyncError ? null : (syncError ?? this.syncError),
        paste: paste ?? this.paste,
        pasteCount: pasteCount ?? this.pasteCount,
        pasting: pasting ?? this.pasting,
        pasteError: clearPasteError ? null : (pasteError ?? this.pasteError),
      );

  @override
  List<Object?> get props =>
      [settings, options, optionsLoading, optionsError, sync, syncError, paste, pasteCount, pasting, pasteError];
}

/// Settings > Snipe-IT (IP-1136): Vanta's shape. It polls only while a run is in flight, and re-reads the settings when
/// the run ends so the last run's report and plan appear without a reload.
class SnipeItBloc extends Bloc<SnipeItEvent, SnipeItState> with Polling<SnipeItEvent, SnipeItState> {
  SnipeItBloc({
    required GetSnipeItSettings getSettings,
    required UpdateSnipeItSettings updateSettings,
    required GetSnipeItOptions getOptions,
    required AllowNextSnipeItRun allowNextRun,
    required StartSnipeItSync startSync,
    required GetSnipeItSyncStatus getSyncStatus,
    ParseSnipeItOfficeNetworks? parseOfficeNetworks,
  })  : _parseOfficeNetworks = parseOfficeNetworks,
        _getSettings = getSettings,
        _updateSettings = updateSettings,
        _getOptions = getOptions,
        _allowNextRun = allowNextRun,
        _startSync = startSync,
        _getSyncStatus = getSyncStatus,
        super(const SnipeItState()) {
    on<SnipeItRequested>(_onRequested);
    on<SnipeItSaveRequested>(_onSave);
    on<SnipeItEdited>((_, emit) => emit(state.copyWith(
          settings: state.settings.copyWith(saved: false, clearError: true, fieldErrors: const {}),
        )));
    on<SnipeItOptionsRequested>(_onOptions);
    on<SnipeItSyncRequested>(_onSync);
    on<SnipeItSyncStatusRequested>(_onSyncStatus);
    on<SnipeItAllowNextRunRequested>(_onAllowNextRun);
    on<SnipeItOfficeNetworksPasted>(_onPasted);
  }

  /// A run is paced at about 85 Snipe requests a minute, so it takes minutes: a slow poll is plenty.
  static const pollInterval = Duration(seconds: 5);

  final GetSnipeItSettings _getSettings;
  final UpdateSnipeItSettings _updateSettings;
  final GetSnipeItOptions _getOptions;
  final AllowNextSnipeItRun _allowNextRun;
  final StartSnipeItSync _startSync;
  final GetSnipeItSyncStatus _getSyncStatus;
  final ParseSnipeItOfficeNetworks? _parseOfficeNetworks;

  Future<void> _onPasted(SnipeItOfficeNetworksPasted event, Emitter<SnipeItState> emit) async {
    final parse = _parseOfficeNetworks;
    if (parse == null || event.text.trim().isEmpty) {
      return;
    }

    emit(state.copyWith(pasting: true, clearPasteError: true));
    try {
      final paste = await parse(event.text);
      emit(state.copyWith(paste: paste, pasteCount: state.pasteCount + 1, pasting: false));
    } on ApiException catch (error) {
      emit(state.copyWith(pasting: false, pasteError: error.message));
    }
  }

  Future<void> _onRequested(SnipeItRequested event, Emitter<SnipeItState> emit) async {
    emit(state.copyWith(settings: state.settings.copyWith(loading: true, clearError: true)));
    try {
      final settings = await _getSettings();
      final sync = await _getSyncStatus();
      emit(state.copyWith(settings: state.settings.copyWith(value: settings, loading: false), sync: sync));
      // A run the timer started is worth following too.
      if (sync.running) {
        startPolling(pollInterval, const SnipeItSyncStatusRequested());
      }
    } on ApiException catch (error) {
      emit(state.copyWith(settings: state.settings.copyWith(loading: false, error: error.message)));
    }
  }

  Future<void> _onSave(SnipeItSaveRequested event, Emitter<SnipeItState> emit) async {
    emit(state.copyWith(
      settings: state.settings.copyWith(saving: true, saved: false, clearError: true, fieldErrors: const {}),
    ));
    try {
      final saved = await _updateSettings(event.update);
      emit(state.copyWith(settings: state.settings.copyWith(value: saved, saving: false, saved: true)));
    } on ApiException catch (error) {
      emit(state.copyWith(
        settings: state.settings.copyWith(
          saving: false,
          error: error.validationErrors.isEmpty ? error.message : null,
          fieldErrors: error.validationErrors,
        ),
      ));
    }
  }

  Future<void> _onOptions(SnipeItOptionsRequested event, Emitter<SnipeItState> emit) async {
    emit(state.copyWith(optionsLoading: true, clearOptionsError: true));
    try {
      emit(state.copyWith(options: await _getOptions(), optionsLoading: false));
    } on ApiException catch (error) {
      emit(state.copyWith(optionsLoading: false, optionsError: error.message));
    }
  }

  Future<void> _onSync(SnipeItSyncRequested event, Emitter<SnipeItState> emit) async {
    emit(state.copyWith(clearSyncError: true));
    try {
      emit(state.copyWith(sync: await _startSync()));
      startPolling(pollInterval, const SnipeItSyncStatusRequested());
    } on ApiException catch (error) {
      emit(state.copyWith(syncError: error.message));
    }
  }

  Future<void> _onSyncStatus(SnipeItSyncStatusRequested event, Emitter<SnipeItState> emit) async {
    try {
      final sync = await _getSyncStatus();
      final finished = state.sync.running && !sync.running;
      emit(state.copyWith(sync: sync));
      if (!sync.running) {
        stopPolling();
      }

      // The run's report lives on the settings, so a finished run means one more read.
      if (finished) {
        emit(state.copyWith(settings: state.settings.copyWith(value: await _getSettings())));
      }
    } on ApiException catch (error) {
      stopPolling();
      emit(state.copyWith(syncError: error.message));
    }
  }

  Future<void> _onAllowNextRun(SnipeItAllowNextRunRequested event, Emitter<SnipeItState> emit) async {
    emit(state.copyWith(clearSyncError: true));
    try {
      emit(state.copyWith(settings: state.settings.copyWith(value: await _allowNextRun())));
    } on ApiException catch (error) {
      emit(state.copyWith(syncError: error.message));
    }
  }
}
