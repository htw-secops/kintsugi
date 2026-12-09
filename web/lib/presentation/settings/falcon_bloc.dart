import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/network/api_exception.dart';
import '../../domain/entities/settings.dart';
import '../../domain/usecases/settings_usecases.dart';
import 'settings_state.dart';

sealed class FalconSettingsEvent extends Equatable {
  const FalconSettingsEvent();

  @override
  List<Object?> get props => const [];
}

final class FalconSettingsRequested extends FalconSettingsEvent {
  const FalconSettingsRequested();
}

final class FalconSettingsSaveRequested extends FalconSettingsEvent {
  const FalconSettingsSaveRequested({
    required this.enabled,
    required this.clientId,
    required this.clientSecret,
    required this.clearClientSecret,
    required this.apiBaseUrl,
    required this.graceHours,
    required this.browserUpdateApps,
  });

  final bool enabled;
  final String? clientId;

  /// Blank means "keep whatever is stored". The secret is left out of [props] so a bloc observer or a failing test
  /// cannot print it.
  final String? clientSecret;
  final bool clearClientSecret;
  final String? apiBaseUrl;
  final int? graceHours;
  final List<String> browserUpdateApps;

  @override
  List<Object?> get props => [enabled, clientId, clearClientSecret, apiBaseUrl, graceHours, browserUpdateApps];
}

final class FalconSettingsEdited extends FalconSettingsEvent {
  const FalconSettingsEdited();
}

class FalconSettingsBloc extends Bloc<FalconSettingsEvent, SettingsState<FalconSettings>> {
  FalconSettingsBloc({required GetFalconSettings getSettings, required UpdateFalconSettings updateSettings})
      : _getSettings = getSettings,
        _updateSettings = updateSettings,
        super(const SettingsState<FalconSettings>()) {
    on<FalconSettingsRequested>(_onRequested);
    on<FalconSettingsSaveRequested>(_onSave);
    on<FalconSettingsEdited>((_, emit) => emit(state.copyWith(saved: false, clearError: true, fieldErrors: const {})));
  }

  final GetFalconSettings _getSettings;
  final UpdateFalconSettings _updateSettings;

  Future<void> _onRequested(FalconSettingsRequested event, Emitter<SettingsState<FalconSettings>> emit) async {
    emit(state.copyWith(loading: true, clearError: true));
    try {
      emit(state.copyWith(value: await _getSettings(), loading: false));
    } on ApiException catch (error) {
      emit(state.copyWith(loading: false, error: error.message));
    }
  }

  Future<void> _onSave(FalconSettingsSaveRequested event, Emitter<SettingsState<FalconSettings>> emit) async {
    emit(state.copyWith(saving: true, saved: false, clearError: true, fieldErrors: const {}));
    try {
      final saved = await _updateSettings(
        enabled: event.enabled,
        clientId: event.clientId,
        clientSecret: event.clientSecret,
        clearClientSecret: event.clearClientSecret,
        apiBaseUrl: event.apiBaseUrl,
        graceHours: event.graceHours,
        browserUpdateApps: event.browserUpdateApps,
      );
      emit(state.copyWith(value: saved, saving: false, saved: true));
    } on ApiException catch (error) {
      emit(state.copyWith(
        saving: false,
        error: error.validationErrors.isEmpty ? error.message : null,
        fieldErrors: error.validationErrors,
      ));
    }
  }
}
