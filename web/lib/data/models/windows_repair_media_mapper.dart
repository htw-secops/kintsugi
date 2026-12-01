import '../../core/network/json_reader.dart';
import '../../domain/entities/windows_repair_media.dart';

/// Reads a `WindowsRepairMediaStatus`.
WindowsRepairMediaStatus windowsRepairMediaStatusFromJson(Map<String, dynamic> json) => WindowsRepairMediaStatus(
      media: listFromJson(json['media'], windowsRepairMediumFromJson),
      job: json['job'] is Map<String, dynamic>
          ? windowsRepairMediaJobFromJson(json['job'] as Map<String, dynamic>)
          : null,
    );

WindowsRepairMedium windowsRepairMediumFromJson(Map<String, dynamic> json) => WindowsRepairMedium(
      fileName: json['fileName'] as String? ?? '',
      sha256: json['sha256'] as String? ?? '',
      sizeBytes: (json['sizeBytes'] as num?)?.toInt() ?? 0,
      build: (json['build'] as num?)?.toInt() ?? 0,
      language: json['language'] as String? ?? '',
      mirroredUtc: dateTimeRequiredFromJson(json['mirroredUtc']),
      requestedBy: json['requestedBy'] as String? ?? '',
    );

/// Reads a `WindowsRepairMediaJob`, which is also the whole of the 202 a request answers with.
WindowsRepairMediaJob windowsRepairMediaJobFromJson(Map<String, dynamic> json) => WindowsRepairMediaJob(
      build: (json['build'] as num?)?.toInt() ?? 0,
      language: json['language'] as String? ?? '',
      requestedBy: json['requestedBy'] as String? ?? '',
      // A state this client does not know reads as failed, so the screen stops polling and shows
      // the error rather than spinning on something it cannot follow.
      state: enumFromJson(
        json['state'],
        WindowsRepairMediaJobState.values,
        const ['Queued', 'Downloading', 'Failed'],
        WindowsRepairMediaJobState.failed,
      ),
      error: json['error'] as String?,
    );
