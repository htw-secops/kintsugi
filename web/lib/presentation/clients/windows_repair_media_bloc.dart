import 'package:bloc/bloc.dart';
import 'package:equatable/equatable.dart';

import '../../core/bloc/polling.dart';
import '../../core/network/api_exception.dart';
import '../../domain/entities/windows_repair_media.dart';
import '../../domain/usecases/client_usecases.dart';
import '../settings/settings_state.dart';

sealed class WindowsRepairMediaEvent extends Equatable {
  const WindowsRepairMediaEvent();

  @override
  List<Object?> get props => const [];
}

/// Reads the card. Also the poll, without the spinner, while a download is queued or running.
final class WindowsRepairMediaRequested extends WindowsRepairMediaEvent {
  const WindowsRepairMediaRequested({this.showSpinner = true});

  final bool showSpinner;

  @override
  List<Object?> get props => [showSpinner];
}

final class WindowsRepairMediaMirrorRequested extends WindowsRepairMediaEvent {
  const WindowsRepairMediaMirrorRequested({
    required this.downloadUrl,
    required this.sha256,
    required this.build,
    required this.language,
  });

  final String downloadUrl;
  final String sha256;
  final int build;
  final String language;

  @override
  List<Object?> get props => [downloadUrl, sha256, build, language];
}

/// The Clients screen's Windows repair media card.
///
/// Its state is the settings screens' [SettingsState], because the card is the same shape: a value,
/// a form whose 400s go under the field the server named ([SettingsState.errorFor]), and [saved],
/// which here is true right after a request was accepted and is what clears the form.
///
/// Its own bloc rather than more of `ClientsBloc`, because that one deliberately never polls and
/// this one has to: a download is about 7 GB and can take tens of minutes.
class WindowsRepairMediaBloc extends Bloc<WindowsRepairMediaEvent, SettingsState<WindowsRepairMediaStatus>>
    with Polling<WindowsRepairMediaEvent, SettingsState<WindowsRepairMediaStatus>> {
  WindowsRepairMediaBloc({
    required GetWindowsRepairMedia getMedia,
    required RequestWindowsRepairMedia requestMedia,
  })  : _getMedia = getMedia,
        _requestMedia = requestMedia,
        super(const SettingsState()) {
    on<WindowsRepairMediaRequested>(_onRequested);
    on<WindowsRepairMediaMirrorRequested>(_onMirror);
  }

  static const pollInterval = Duration(seconds: 10);

  final GetWindowsRepairMedia _getMedia;
  final RequestWindowsRepairMedia _requestMedia;

  Future<void> _onRequested(
    WindowsRepairMediaRequested event,
    Emitter<SettingsState<WindowsRepairMediaStatus>> emit,
  ) async {
    if (event.showSpinner) emit(state.copyWith(loading: true, clearError: true));
    try {
      final status = await _getMedia();
      emit(state.copyWith(value: status, loading: false));
      // Keyed off the server's answer, not off this browser having asked: a download another
      // administrator started is followed the same way.
      _followIf(status.isRunning);
    } on ApiException catch (error) {
      // Stop rather than hammer a server answering with errors; the card keeps what it last had.
      stopPolling();
      emit(state.copyWith(loading: false, error: error.message));
    }
  }

  Future<void> _onMirror(
    WindowsRepairMediaMirrorRequested event,
    Emitter<SettingsState<WindowsRepairMediaStatus>> emit,
  ) async {
    emit(state.copyWith(saving: true, saved: false, clearError: true, fieldErrors: const {}));
    try {
      final job = await _requestMedia(
        downloadUrl: event.downloadUrl,
        sha256: event.sha256,
        build: event.build,
        language: event.language,
      );
      emit(state.copyWith(
        value: WindowsRepairMediaStatus(media: state.value?.media ?? const [], job: job),
        saving: false,
        saved: true,
      ));
      _followIf(job.isRunning);
    } on ApiException catch (error) {
      // A 400 names its field (downloadUrl, sha256, build or language); a 409 is a title with no
      // field, and is shown at the form.
      emit(state.copyWith(
        saving: false,
        error: error.validationErrors.isEmpty ? error.message : null,
        fieldErrors: error.validationErrors,
      ));
    }
  }

  void _followIf(bool running) =>
      running ? startPolling(pollInterval, const WindowsRepairMediaRequested(showSpinner: false)) : stopPolling();
}
