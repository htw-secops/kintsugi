import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/network/api_exception.dart';
import '../../domain/entities/settings.dart';
import '../../domain/repositories/repositories.dart';
import '../../domain/usecases/settings_usecases.dart';
import 'settings_state.dart';

sealed class WarrantyEvent extends Equatable {
  const WarrantyEvent();

  @override
  List<Object?> get props => const [];
}

/// Reads the settings and the last lookup's outcome. Also what "Refresh Status" sends.
final class WarrantyRequested extends WarrantyEvent {
  const WarrantyRequested();
}

final class WarrantySaveRequested extends WarrantyEvent {
  const WarrantySaveRequested(this.update);

  final WarrantySettingsUpdate update;

  // The secrets are left out on purpose: an event's props end up in logs and test failure output.
  @override
  List<Object?> get props => [update.enabled, update.hpClientId, update.surfaceTenantId, update.surfaceClientId];
}

final class WarrantyEdited extends WarrantyEvent {
  const WarrantyEdited();
}

/// Settings > Warranty. It does not poll, for the Outlook Signatures screen's reason: a poll re-hydrating
/// the form would overwrite what somebody is typing. "Refresh Status" re-reads on request instead.
class WarrantyBloc extends Bloc<WarrantyEvent, SettingsState<WarrantySettings>> {
  WarrantyBloc({
    required GetWarrantySettings getSettings,
    required UpdateWarrantySettings updateSettings,
  })  : _getSettings = getSettings,
        _updateSettings = updateSettings,
        super(const SettingsState()) {
    on<WarrantyRequested>(_onRequested);
    on<WarrantySaveRequested>(_onSave);
    on<WarrantyEdited>((_, emit) => emit(state.copyWith(saved: false, clearError: true, fieldErrors: const {})));
  }

  final GetWarrantySettings _getSettings;
  final UpdateWarrantySettings _updateSettings;

  Future<void> _onRequested(WarrantyRequested event, Emitter<SettingsState<WarrantySettings>> emit) async {
    emit(state.copyWith(loading: true, clearError: true));
    try {
      emit(state.copyWith(value: await _getSettings(), loading: false));
    } on ApiException catch (error) {
      emit(state.copyWith(loading: false, error: error.message));
    }
  }

  Future<void> _onSave(WarrantySaveRequested event, Emitter<SettingsState<WarrantySettings>> emit) async {
    emit(state.copyWith(saving: true, saved: false, clearError: true, fieldErrors: const {}));
    try {
      emit(state.copyWith(value: await _updateSettings(event.update), saving: false, saved: true));
    } on ApiException catch (error) {
      emit(state.copyWith(
        saving: false,
        error: error.validationErrors.isEmpty ? error.message : null,
        fieldErrors: error.validationErrors,
      ));
    }
  }
}
