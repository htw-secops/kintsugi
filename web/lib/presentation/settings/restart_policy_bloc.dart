import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/network/api_exception.dart';
import '../../domain/entities/settings.dart';
import '../../domain/usecases/settings_usecases.dart';
import 'settings_state.dart';

sealed class RestartPolicyEvent extends Equatable {
  const RestartPolicyEvent();

  @override
  List<Object?> get props => const [];
}

final class RestartPolicyRequested extends RestartPolicyEvent {
  const RestartPolicyRequested();
}

final class RestartPolicySaveRequested extends RestartPolicyEvent {
  const RestartPolicySaveRequested(this.settings);

  final RestartPolicySettings settings;

  @override
  List<Object?> get props => [settings];
}

/// Clears the "saved" confirmation as soon as the form is edited, so it does not sit over changes not yet saved.
final class RestartPolicyEdited extends RestartPolicyEvent {
  const RestartPolicyEdited();
}

class RestartPolicyBloc extends Bloc<RestartPolicyEvent, SettingsState<RestartPolicySettings>> {
  RestartPolicyBloc({
    required GetRestartPolicySettings getSettings,
    required UpdateRestartPolicySettings updateSettings,
  })  : _getSettings = getSettings,
        _updateSettings = updateSettings,
        super(const SettingsState()) {
    on<RestartPolicyRequested>(_onRequested);
    on<RestartPolicySaveRequested>(_onSave);
    on<RestartPolicyEdited>((_, emit) => emit(state.copyWith(saved: false, clearError: true, fieldErrors: const {})));
  }

  final GetRestartPolicySettings _getSettings;
  final UpdateRestartPolicySettings _updateSettings;

  Future<void> _onRequested(RestartPolicyRequested event, Emitter<SettingsState<RestartPolicySettings>> emit) async {
    emit(state.copyWith(loading: true, clearError: true));
    try {
      emit(state.copyWith(value: await _getSettings(), loading: false));
    } on ApiException catch (error) {
      emit(state.copyWith(loading: false, error: error.message));
    }
  }

  Future<void> _onSave(RestartPolicySaveRequested event, Emitter<SettingsState<RestartPolicySettings>> emit) async {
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
