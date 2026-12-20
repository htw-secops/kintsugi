import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/network/api_exception.dart';
import '../../domain/entities/wifi_network.dart';
import '../../domain/usecases/wifi_usecases.dart';

sealed class WifiEvent extends Equatable {
  const WifiEvent();

  @override
  List<Object?> get props => const [];
}

final class WifiRequested extends WifiEvent {
  const WifiRequested({this.showSpinner = true});

  /// False for the Reload button: the table is already on screen.
  final bool showSpinner;

  @override
  List<Object?> get props => [showSpinner];
}

/// Expands (or collapses) one network's row to list its devices. One at a time.
final class WifiRowToggled extends WifiEvent {
  const WifiRowToggled(this.id);

  final String id;

  @override
  List<Object?> get props => [id];
}

/// The dialog opened: clears the last save's refusal.
final class WifiEditorOpened extends WifiEvent {
  const WifiEditorOpened();
}

/// Adds a network ([id] null) or changes one.
final class WifiSaved extends WifiEvent {
  const WifiSaved(this.id, this.draft);

  final String? id;
  final WifiNetworkDraft draft;

  @override
  List<Object?> get props => [id, draft];
}

final class WifiDeleted extends WifiEvent {
  const WifiDeleted(this.id);

  final String id;

  @override
  List<Object?> get props => [id];
}

/// The fields of `SaveWifiNetworkRequest` a validation error can name, lower-cased. FluentValidation keys its
/// errors by the command's property name (`Passphrase`), model binding by a JSON path (`$.security`).
const wifiFormFields = {'ssid', 'security', 'passphrase', 'hidden', 'windows', 'macos', 'linux', 'everyone', 'hostnames', 'replaces'};

/// The form field a server error key belongs to, or null.
String? wifiFieldOf(String key) {
  var field = key.toLowerCase();
  if (field.startsWith(r'$.')) field = field.substring(2);
  final bracket = field.indexOf('[');
  if (bracket > 0) field = field.substring(0, bracket);
  return wifiFormFields.contains(field) ? field : null;
}

class WifiState extends Equatable {
  const WifiState({
    this.loading = true,
    this.networks,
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
  final List<WifiNetwork>? networks;

  /// A write is in flight: one flag for the screen, so two writes never race.
  final bool busy;
  final String? error;
  final String? notice;
  final String? expandedId;
  final List<WifiNetworkHost>? hosts;
  final bool hostsLoading;
  final String? hostsError;
  final Map<String, List<String>> saveFieldErrors;
  final String? saveError;

  /// Counts accepted saves: the dialog notes it when Save is pressed and closes when it moves.
  final int savedCount;

  WifiState copyWith({
    bool? loading,
    List<WifiNetwork>? networks,
    bool? busy,
    String? error,
    String? notice,
    String? expandedId,
    List<WifiNetworkHost>? hosts,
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
      WifiState(
        loading: loading ?? this.loading,
        networks: networks ?? this.networks,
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
  List<Object?> get props =>
      [loading, networks, busy, error, notice, expandedId, hosts, hostsLoading, hostsError, saveFieldErrors, saveError, savedCount];
}

/// The Wi-Fi screen. No polling, like Printers: counts move only as devices check in, hourly, so there is a
/// Reload button.
class WifiBloc extends Bloc<WifiEvent, WifiState> {
  WifiBloc({
    required GetWifiNetworks getNetworks,
    required SaveWifiNetwork saveNetwork,
    required DeleteWifiNetwork deleteNetwork,
    required GetWifiNetworkHosts getHosts,
  })  : _getNetworks = getNetworks,
        _saveNetwork = saveNetwork,
        _deleteNetwork = deleteNetwork,
        _getHosts = getHosts,
        super(const WifiState()) {
    on<WifiRequested>(_onRequested);
    on<WifiRowToggled>(_onToggled);
    on<WifiEditorOpened>((_, emit) => emit(state.copyWith(clearSaveErrors: true)));
    on<WifiSaved>(_onSaved);
    on<WifiDeleted>(_onDeleted);
  }

  final GetWifiNetworks _getNetworks;
  final SaveWifiNetwork _saveNetwork;
  final DeleteWifiNetwork _deleteNetwork;
  final GetWifiNetworkHosts _getHosts;

  Future<void> _onRequested(WifiRequested event, Emitter<WifiState> emit) async {
    emit(state.copyWith(loading: event.showSpinner ? true : null, clearMessages: true));
    try {
      emit(state.copyWith(loading: false, networks: await _getNetworks()));
    } on ApiException catch (error) {
      emit(state.copyWith(loading: false, error: error.message));
    } catch (_) {
      emit(state.copyWith(loading: false, error: unreadableWifiAnswer));
    }
    if (state.expandedId case final id?) await _loadHosts(id, emit);
  }

  Future<void> _onToggled(WifiRowToggled event, Emitter<WifiState> emit) async {
    if (state.expandedId == event.id) {
      emit(state.copyWith(clearExpanded: true));
      return;
    }
    emit(state.copyWith(expandedId: event.id, clearHosts: true));
    await _loadHosts(event.id, emit);
  }

  Future<void> _loadHosts(String id, Emitter<WifiState> emit) async {
    emit(state.copyWith(hostsLoading: true));
    bool current() => state.expandedId == id;
    try {
      final hosts = await _getHosts(id);
      if (current()) emit(state.copyWith(hostsLoading: false, hosts: hosts));
    } on ApiException catch (error) {
      if (current()) emit(state.copyWith(hostsLoading: false, hostsError: error.message));
    } catch (_) {
      if (current()) emit(state.copyWith(hostsLoading: false, hostsError: unreadableWifiAnswer));
    }
  }

  Future<void> _onSaved(WifiSaved event, Emitter<WifiState> emit) async {
    emit(state.copyWith(busy: true, clearMessages: true, clearSaveErrors: true));
    try {
      await _saveNetwork(event.id, event.draft);
      final networks = await _getNetworks();
      emit(state.copyWith(
        busy: false,
        loading: false,
        networks: networks,
        savedCount: state.savedCount + 1,
        notice: event.id == null
            ? 'Added ${event.draft.ssid}. Devices pick it up at their next hourly check-in.'
            : 'Saved ${event.draft.ssid}. Devices that have it follow at their next hourly check-in.',
      ));
    } on ApiException catch (error) {
      final byField = <String, List<String>>{};
      final elsewhere = <String>[];
      for (final MapEntry(:key, :value) in error.validationErrors.entries) {
        final field = wifiFieldOf(key);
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
      emit(state.copyWith(busy: false, saveError: unreadableWifiAnswer));
    }
    if (state.expandedId case final id? when event.id == id) await _loadHosts(id, emit);
  }

  Future<void> _onDeleted(WifiDeleted event, Emitter<WifiState> emit) async {
    final matching = (state.networks ?? const []).where((n) => n.id == event.id);
    final name = matching.isEmpty ? 'the network' : matching.first.ssid;
    emit(state.copyWith(busy: true, clearMessages: true));
    try {
      await _deleteNetwork(event.id);
      final networks = await _getNetworks();
      emit(state.copyWith(
        busy: false,
        loading: false,
        networks: networks,
        clearExpanded: state.expandedId == event.id,
        notice: 'Deleted $name. Each device that has it forgets it at its next hourly check-in.',
      ));
    } on ApiException catch (error) {
      emit(state.copyWith(busy: false, error: error.message));
    } catch (_) {
      emit(state.copyWith(busy: false, error: unreadableWifiAnswer));
    }
  }
}

/// Shown when the server answered but not in a shape the mapper accepts.
const unreadableWifiAnswer = "The server's answer could not be read. Press Reload.";
