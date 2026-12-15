import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/network/api_exception.dart';
import '../../domain/entities/location.dart';
import '../../domain/usecases/location_usecases.dart';
import 'settings_state.dart';

sealed class LocationSettingsEvent extends Equatable {
  const LocationSettingsEvent();

  @override
  List<Object?> get props => const [];
}

final class LocationSettingsRequested extends LocationSettingsEvent {
  const LocationSettingsRequested();
}

final class LocationSettingsSaveRequested extends LocationSettingsEvent {
  const LocationSettingsSaveRequested(this.settings);

  final LocationSettings settings;

  @override
  List<Object?> get props => [settings];
}

/// Clears the "saved" confirmation as soon as the form is edited.
final class LocationSettingsEdited extends LocationSettingsEvent {
  const LocationSettingsEdited();
}

class LocationSettingsBloc extends Bloc<LocationSettingsEvent, SettingsState<LocationSettings>> {
  LocationSettingsBloc({required GetLocationSettings getSettings, required UpdateLocationSettings updateSettings})
      : _getSettings = getSettings,
        _updateSettings = updateSettings,
        super(const SettingsState()) {
    on<LocationSettingsRequested>(_onRequested);
    on<LocationSettingsSaveRequested>(_onSave);
    on<LocationSettingsEdited>((_, emit) => emit(state.copyWith(saved: false, clearError: true, fieldErrors: const {})));
  }

  final GetLocationSettings _getSettings;
  final UpdateLocationSettings _updateSettings;

  Future<void> _onRequested(LocationSettingsRequested event, Emitter<SettingsState<LocationSettings>> emit) async {
    emit(state.copyWith(loading: true, clearError: true));
    try {
      emit(state.copyWith(value: await _getSettings(), loading: false));
    } on ApiException catch (error) {
      emit(state.copyWith(loading: false, error: error.message));
    }
  }

  Future<void> _onSave(LocationSettingsSaveRequested event, Emitter<SettingsState<LocationSettings>> emit) async {
    emit(state.copyWith(saving: true, saved: false, clearError: true, fieldErrors: const {}));
    try {
      emit(state.copyWith(value: await _updateSettings(event.settings), saving: false, saved: true));
    } on ApiException catch (error) {
      emit(state.copyWith(
        saving: false,
        error: error.validationErrors.isEmpty ? error.message : null,
        fieldErrors: error.validationErrors,
      ));
    }
  }
}
