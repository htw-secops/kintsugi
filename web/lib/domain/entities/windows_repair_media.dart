import 'package:equatable/equatable.dart';

/// One copy of Microsoft's Windows 11 ISO this server offers for repair installs. Mirrors
/// `WindowsRepairMedium` (`IWindowsRepairMedia.cs`). Its `signature` is left out: the agent
/// verifies it, and nothing on this screen reads it.
class WindowsRepairMedium extends Equatable {
  const WindowsRepairMedium({
    required this.fileName,
    required this.sha256,
    required this.sizeBytes,
    required this.build,
    required this.language,
    required this.mirroredUtc,
    required this.requestedBy,
  });

  final String fileName;
  final String sha256;
  final int sizeBytes;
  final int build;

  /// The tag Windows reports, `en-GB` or `en-US`: an agent takes the medium matching its own.
  final String language;

  final DateTime mirroredUtc;
  final String requestedBy;

  @override
  List<Object?> get props => [fileName, sha256, sizeBytes, build, language, mirroredUtc, requestedBy];
}

/// `WindowsRepairMediaJob.State`, which the server writes as a plain string rather than an enum.
enum WindowsRepairMediaJobState { queued, downloading, failed }

/// The download queued, running or last failed. A download that succeeds becomes a medium and
/// leaves no job. Mirrors `WindowsRepairMediaJob`, less the link, hash and signature, which the
/// screen does not show.
class WindowsRepairMediaJob extends Equatable {
  const WindowsRepairMediaJob({
    required this.build,
    required this.language,
    required this.requestedBy,
    required this.state,
    required this.error,
  });

  final int build;
  final String language;
  final String requestedBy;
  final WindowsRepairMediaJobState state;
  final String? error;

  /// Queued or downloading: the screen polls, and the server refuses a second request (409).
  bool get isRunning => state != WindowsRepairMediaJobState.failed;

  @override
  List<Object?> get props => [build, language, requestedBy, state, error];
}

/// `GET /api/admin/windows-media`. Mirrors `WindowsRepairMediaStatus`.
class WindowsRepairMediaStatus extends Equatable {
  const WindowsRepairMediaStatus({required this.media, required this.job});

  final List<WindowsRepairMedium> media;
  final WindowsRepairMediaJob? job;

  bool get isRunning => job?.isRunning ?? false;

  @override
  List<Object?> get props => [media, job];
}
