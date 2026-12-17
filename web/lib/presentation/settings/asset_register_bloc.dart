import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/network/api_exception.dart';
import '../../domain/entities/settings.dart';
import '../../domain/usecases/settings_usecases.dart';
import 'settings_state.dart';

sealed class AssetRegisterEvent extends Equatable {
  const AssetRegisterEvent();

  @override
  List<Object?> get props => const [];
}

/// Reads the settings and the last pull's outcome. Also what "Refresh Status" sends.
final class AssetRegisterRequested extends AssetRegisterEvent {
  const AssetRegisterRequested();
}

final class AssetRegisterSaveRequested extends AssetRegisterEvent {
  const AssetRegisterSaveRequested({
    required this.enabled,
    required this.endpointUrl,
    required this.healthAudience,
    required this.healthCallers,
    required this.horizonCallers,
    required this.kevCallers,
    required this.removalCallers,
  });

  final bool enabled;
  final String? endpointUrl;
  final String? healthAudience;
  final List<String> healthCallers;
  final List<String> horizonCallers;
  final List<String> kevCallers;
  final List<String> removalCallers;

  @override
  List<Object?> get props => [enabled, endpointUrl, healthAudience, healthCallers, horizonCallers, kevCallers, removalCallers];
}

final class AssetRegisterEdited extends AssetRegisterEvent {
  const AssetRegisterEdited();
}

/// "Pull now": pulls with the *saved* settings, then re-reads them so the status line shows the result.
final class AssetRegisterPullRequested extends AssetRegisterEvent {
  const AssetRegisterPullRequested();
}

/// The shared settings shape, plus how the last "Pull now" went. Kept apart from the settings error so a
/// failed pull does not read as a failed save.
class AssetRegisterState extends Equatable {
  const AssetRegisterState({
    this.settings = const SettingsState<AssetRegisterSettings>(),
    this.pulling = false,
    this.pulled = false,
    this.pullResult,
    this.pullError,
  });

  final SettingsState<AssetRegisterSettings> settings;
  final bool pulling;

  /// A pull was asked for and answered. [pullResult] null with this true is a pull that is not enabled.
  final bool pulled;
  final AssetRegisterPullResult? pullResult;

  /// The request itself failed (as opposed to the register answering `error`, which is in [pullResult]).
  final String? pullError;

  AssetRegisterState copyWith({SettingsState<AssetRegisterSettings>? settings}) => AssetRegisterState(
        settings: settings ?? this.settings,
        pulling: pulling,
        pulled: pulled,
        pullResult: pullResult,
        pullError: pullError,
      );

  @override
  List<Object?> get props => [settings, pulling, pulled, pullResult, pullError];
}

/// Settings > Asset Register. It does not poll, for the Outlook Signatures screen's reason: a poll
/// re-hydrating the form would overwrite what somebody is typing. "Refresh Status" re-reads on request.
class AssetRegisterBloc extends Bloc<AssetRegisterEvent, AssetRegisterState> {
  AssetRegisterBloc({
    required GetAssetRegisterSettings getSettings,
    required UpdateAssetRegisterSettings updateSettings,
    required PullAssetRegister pull,
  })  : _getSettings = getSettings,
        _updateSettings = updateSettings,
        _pull = pull,
        super(const AssetRegisterState()) {
    on<AssetRegisterRequested>((_, emit) => _read(emit));
    on<AssetRegisterSaveRequested>(_onSave);
    on<AssetRegisterEdited>((_, emit) => emit(
          state.copyWith(settings: state.settings.copyWith(saved: false, clearError: true, fieldErrors: const {})),
        ));
    on<AssetRegisterPullRequested>(_onPull);
  }

  final GetAssetRegisterSettings _getSettings;
  final UpdateAssetRegisterSettings _updateSettings;
  final PullAssetRegister _pull;

  Future<void> _read(Emitter<AssetRegisterState> emit) async {
    emit(state.copyWith(settings: state.settings.copyWith(loading: true, clearError: true)));
    try {
      final settings = await _getSettings();
      emit(state.copyWith(settings: state.settings.copyWith(value: settings, loading: false)));
    } on ApiException catch (error) {
      emit(state.copyWith(settings: state.settings.copyWith(loading: false, error: error.message)));
    }
  }

  Future<void> _onSave(AssetRegisterSaveRequested event, Emitter<AssetRegisterState> emit) async {
    emit(state.copyWith(
      settings: state.settings.copyWith(saving: true, saved: false, clearError: true, fieldErrors: const {}),
    ));
    try {
      final saved = await _updateSettings(
        enabled: event.enabled,
        endpointUrl: event.endpointUrl,
        healthAudience: event.healthAudience,
        healthCallers: event.healthCallers,
        horizonCallers: event.horizonCallers,
        kevCallers: event.kevCallers,
        removalCallers: event.removalCallers,
      );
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

  Future<void> _onPull(AssetRegisterPullRequested event, Emitter<AssetRegisterState> emit) async {
    emit(AssetRegisterState(settings: state.settings, pulling: true));
    try {
      final result = await _pull();
      emit(AssetRegisterState(settings: state.settings, pulled: true, pullResult: result));
    } on ApiException catch (error) {
      emit(AssetRegisterState(settings: state.settings, pullError: error.message));
    }
    await _read(emit);
  }
}
