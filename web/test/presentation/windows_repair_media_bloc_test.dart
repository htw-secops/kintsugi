import 'package:bloc_test/bloc_test.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/domain/entities/windows_repair_media.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/client_usecases.dart';
import 'package:kintsugi_web/presentation/clients/windows_repair_media_bloc.dart';
import 'package:kintsugi_web/presentation/settings/settings_state.dart';

final _medium = WindowsRepairMedium(
  fileName: 'windows-26100-en-GB-1a2b3c4d5e6f.iso',
  sha256: 'a' * 64,
  sizeBytes: 7340032000,
  build: 26100,
  language: 'en-GB',
  mirroredUtc: DateTime.utc(2026, 11, 1),
  requestedBy: 'Shane Hughes',
);

WindowsRepairMediaJob _job(WindowsRepairMediaJobState state) => WindowsRepairMediaJob(
      build: 26300,
      language: 'en-GB',
      requestedBy: 'Shane Hughes',
      state: state,
      error: null,
    );

class _FakeRepository implements WindowsRepairMediaRepository {
  WindowsRepairMediaStatus current = WindowsRepairMediaStatus(media: [_medium], job: null);
  Object? requestFailure;
  final requests = <(String, String, int, String)>[];

  @override
  Future<WindowsRepairMediaStatus> status() async => current;

  @override
  Future<WindowsRepairMediaJob> request({
    required String downloadUrl,
    required String sha256,
    required int build,
    required String language,
  }) async {
    requests.add((downloadUrl, sha256, build, language));
    if (requestFailure != null) throw requestFailure!;
    return _job(WindowsRepairMediaJobState.queued);
  }
}

WindowsRepairMediaBloc _bloc(_FakeRepository repository) => WindowsRepairMediaBloc(
      getMedia: GetWindowsRepairMedia(repository),
      requestMedia: RequestWindowsRepairMedia(repository),
    );

const _mirror = WindowsRepairMediaMirrorRequested(
  downloadUrl: 'https://software.download.prss.microsoft.com/x.iso',
  sha256: 'not-a-hash',
  build: 26300,
  language: 'en-GB',
);

typedef _State = SettingsState<WindowsRepairMediaStatus>;

void main() {
  late _FakeRepository repository;
  setUp(() => repository = _FakeRepository());

  blocTest<WindowsRepairMediaBloc, _State>(
    'loads the media, and with no job in flight does not poll',
    build: () => _bloc(repository),
    act: (bloc) => bloc.add(const WindowsRepairMediaRequested()),
    expect: () => [
      isA<_State>().having((s) => s.loading, 'loading', isTrue),
      isA<_State>()
          .having((s) => s.loading, 'loading', isFalse)
          .having((s) => s.value?.media, 'media', [_medium]),
    ],
    verify: (bloc) => expect(bloc.isPolling, isFalse),
  );

  blocTest<WindowsRepairMediaBloc, _State>(
    'an accepted request shows the queued job, clears the form, and starts polling',
    build: () => _bloc(repository),
    seed: () => _State(value: WindowsRepairMediaStatus(media: [_medium], job: null), loading: false),
    act: (bloc) => bloc.add(_mirror),
    expect: () => [
      isA<_State>().having((s) => s.saving, 'saving', isTrue),
      isA<_State>()
          .having((s) => s.saving, 'saving', isFalse)
          .having((s) => s.saved, 'saved', isTrue)
          .having((s) => s.value?.media, 'media kept', [_medium])
          .having((s) => s.value?.job?.state, 'job', WindowsRepairMediaJobState.queued),
    ],
    verify: (bloc) {
      expect(repository.requests, [(_mirror.downloadUrl, _mirror.sha256, 26300, 'en-GB')]);
      expect(bloc.isPolling, isTrue);
    },
  );

  blocTest<WindowsRepairMediaBloc, _State>(
    "a 400 puts the server's message under the field it named, matched case-insensitively",
    build: () => _bloc(repository
      ..requestFailure = const ApiException(
        'The SHA-256 must be the 64 hexadecimal characters Microsoft lists under "Verify your download".',
        statusCode: 400,
        validationErrors: {
          'Sha256': ['The SHA-256 must be the 64 hexadecimal characters Microsoft lists under "Verify your download".'],
        },
      )),
    seed: () => _State(value: WindowsRepairMediaStatus(media: [_medium], job: null), loading: false),
    act: (bloc) => bloc.add(_mirror),
    skip: 1,
    expect: () => [
      isA<_State>()
          .having((s) => s.saving, 'saving', isFalse)
          .having((s) => s.saved, 'saved', isFalse)
          .having((s) => s.error, 'form error', isNull)
          .having((s) => s.errorFor('sha256'), 'sha256', startsWith('The SHA-256 must be'))
          .having((s) => s.errorFor('build'), 'build', isNull),
    ],
    verify: (bloc) => expect(bloc.isPolling, isFalse),
  );

  blocTest<WindowsRepairMediaBloc, _State>(
    'a 409 has no field, so its message is shown at the form',
    build: () => _bloc(repository
      ..requestFailure = const ApiException('Another download is already queued or running.', statusCode: 409)),
    seed: () => _State(value: WindowsRepairMediaStatus(media: [_medium], job: null), loading: false),
    act: (bloc) => bloc.add(_mirror),
    skip: 1,
    expect: () => [
      isA<_State>()
          .having((s) => s.error, 'form error', 'Another download is already queued or running.')
          .having((s) => s.fieldErrors, 'field errors', isEmpty),
    ],
  );

  test('polls while a download runs and stops when the job ends', () async {
    repository.current = WindowsRepairMediaStatus(media: const [], job: _job(WindowsRepairMediaJobState.downloading));
    final bloc = _bloc(repository);
    addTearDown(bloc.close);

    bloc.add(const WindowsRepairMediaRequested());
    await bloc.stream.firstWhere((s) => !s.loading);
    expect(bloc.isPolling, isTrue);

    // Still downloading: the poll keeps going.
    bloc.add(const WindowsRepairMediaRequested(showSpinner: false));
    await pumpEventQueue();
    expect(bloc.isPolling, isTrue);

    // The download finished: it is a medium now and there is no job.
    repository.current = WindowsRepairMediaStatus(media: [_medium], job: null);
    bloc.add(const WindowsRepairMediaRequested(showSpinner: false));
    await bloc.stream.firstWhere((s) => s.value?.job == null);
    expect(bloc.isPolling, isFalse);
    expect(bloc.state.value?.media, [_medium]);
  });

  test('a failed job stops the polling too, and keeps its error for the card', () async {
    repository.current = WindowsRepairMediaStatus(media: const [], job: _job(WindowsRepairMediaJobState.queued));
    final bloc = _bloc(repository);
    addTearDown(bloc.close);

    bloc.add(const WindowsRepairMediaRequested());
    await bloc.stream.firstWhere((s) => !s.loading);
    expect(bloc.isPolling, isTrue);

    repository.current = const WindowsRepairMediaStatus(
      media: [],
      job: WindowsRepairMediaJob(
        build: 26300,
        language: 'en-GB',
        requestedBy: 'Shane Hughes',
        state: WindowsRepairMediaJobState.failed,
        error: 'The SHA-256 did not match.',
      ),
    );
    bloc.add(const WindowsRepairMediaRequested(showSpinner: false));
    await bloc.stream.firstWhere((s) => s.value?.job?.state == WindowsRepairMediaJobState.failed);
    expect(bloc.isPolling, isFalse);
    expect(bloc.state.value?.job?.error, 'The SHA-256 did not match.');
  });
}
