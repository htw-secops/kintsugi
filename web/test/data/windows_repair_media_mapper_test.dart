import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/windows_repair_media_mapper.dart';
import 'package:kintsugi_web/domain/entities/windows_repair_media.dart';

/// `GET /api/admin/windows-media`, read the way `AdminWindowsRepairMediaController` writes it:
/// `WindowsRepairMediaStatus`, with the job's `state` a plain string rather than an ordinal.
void main() {
  Map<String, dynamic> job(String state, {String? error}) => {
        'downloadUrl': 'https://software.download.prss.microsoft.com/dbazure/Win11_26H2_EnglishInternational_x64.iso',
        'sha256': 'b' * 64,
        'build': 26300,
        'language': 'en-GB',
        'signature': 'c2lnbmF0dXJl',
        'requestedBy': 'Shane Hughes',
        'requestedUtc': '2026-12-01T00:00:00+00:00',
        'state': state,
        'error': error,
      };

  test('reads the media on offer, and a null job as none', () {
    final status = windowsRepairMediaStatusFromJson({
      'media': [
        {
          'fileName': 'windows-26300-en-GB-1a2b3c4d5e6f.iso',
          'sha256': 'a' * 64,
          'sizeBytes': 7340032000,
          'build': 26300,
          'language': 'en-GB',
          'signature': 'c2lnbmF0dXJl',
          'mirroredUtc': '2026-12-01T00:10:00+00:00',
          'requestedBy': 'Shane Hughes',
        },
      ],
      'job': null,
    });

    final medium = status.media.single;
    expect(medium.fileName, 'windows-26300-en-GB-1a2b3c4d5e6f.iso');
    expect(medium.sha256, 'a' * 64);
    expect(medium.sizeBytes, 7340032000);
    expect(medium.build, 26300);
    expect(medium.language, 'en-GB');
    // The same instant, whatever zone the runner is in: the reader converts to local time.
    expect(medium.mirroredUtc.isAtSameMomentAs(DateTime.utc(2026, 12, 1, 0, 10)), isTrue);
    expect(medium.requestedBy, 'Shane Hughes');
    expect(status.job, isNull);
    expect(status.isRunning, isFalse);
  });

  test('reads each job state by name, and only Failed stops the card following it', () {
    final queued = windowsRepairMediaStatusFromJson({'media': [], 'job': job('Queued')}).job!;
    final downloading = windowsRepairMediaStatusFromJson({'media': [], 'job': job('Downloading')}).job!;
    final failed = windowsRepairMediaJobFromJson(job('Failed', error: 'The SHA-256 did not match.'));

    expect(queued.state, WindowsRepairMediaJobState.queued);
    expect(queued.isRunning, isTrue);
    expect(queued.build, 26300);
    expect(queued.language, 'en-GB');
    expect(queued.requestedBy, 'Shane Hughes');
    expect(queued.error, isNull);

    expect(downloading.state, WindowsRepairMediaJobState.downloading);
    expect(downloading.isRunning, isTrue);

    expect(failed.state, WindowsRepairMediaJobState.failed);
    expect(failed.isRunning, isFalse);
    expect(failed.error, 'The SHA-256 did not match.');
  });

  test('a state this client does not know reads as failed, so nothing polls forever', () {
    expect(windowsRepairMediaJobFromJson(job('Verifying')).state, WindowsRepairMediaJobState.failed);
  });
}
