import '../../core/network/json_reader.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/patch_failure.dart';
import 'upgrade_path_mapper.dart';

const _resolutionNames = ['Outstanding', 'PatchSucceeded', 'Dismissed', 'ScriptRepaired', 'FalsePositiveAutoResolved', 'NoLongerApplicable'];

PatchFailureResolution patchFailureResolutionFromJson(Object? raw) => enumFromJson(
      raw,
      PatchFailureResolution.values,
      _resolutionNames,
      PatchFailureResolution.outstanding,
    );

/// Reads a `PatchFailureDto`. Hand-mirrored — see `.claude/rules/hand-mirrored-dtos.md`; nothing
/// in CI cross-checks this against the C# record.
PatchFailure patchFailureFromJson(Map<String, dynamic> json) => PatchFailure(
      id: json['id'] as String? ?? '',
      hostId: json['hostId'] as String? ?? '',
      hostname: json['hostname'] as String? ?? '',
      serialNumber: json['serialNumber'] as String?,
      applicationName: json['applicationName'] as String? ?? '',
      platform: json['platform'] as String?,
      installedVersion: json['installedVersion'] as String?,
      attemptedVersion: json['attemptedVersion'] as String?,
      details: json['details'] as String? ?? '',
      firstFailedUtc: dateTimeRequiredFromJson(json['firstFailedUtc']),
      lastFailedUtc: dateTimeRequiredFromJson(json['lastFailedUtc']),
      failureCount: (json['failureCount'] as num?)?.toInt() ?? 1,
      resolution: patchFailureResolutionFromJson(json['resolution']),
      resolvedUtc: dateTimeFromJson(json['resolvedUtc']),
      hasScript: json['hasScript'] as bool? ?? false,
      scriptSigned: json['scriptSigned'] as bool? ?? false,
      method: upgradeMethodFromJson(json['method']),
      // Absent from an older server's response: the row then reads as never verified, uncategorised.
      lastVerifiedUtc: dateTimeFromJson(json['lastVerifiedUtc']),
      failureCategory: json['failureCategory'] as String?,
      failureSignature: json['failureSignature'] as String?,
      sameFailureCount: ((json['sameFailureCount'] as num?)?.toInt() ?? 1).clamp(1, 1 << 30),
      // Computed server-side. Falling back to the same join this client *can* see keeps an older
      // server's response usable rather than greying out every fix button.
      canFix: json['canFix'] as bool? ??
          (json['platform'] != null && (json['hasScript'] as bool? ?? false)),
      // The server recognises an operating system update and says why it failed; an older server
      // sends none of these and the row reads as an ordinary failure.
      isOperatingSystemUpdate: json['isOperatingSystemUpdate'] as bool? ?? false,
      displayName: json['displayName'] as String?,
      causeTitle: json['causeTitle'] as String?,
      causeExplanation: json['causeExplanation'] as String?,
      suggestedFix: json['suggestedFix'] as String?,
      repairDraftedUtc: dateTimeFromJson(json['repairDraftedUtc']),
      kintsugiRepairing: json['kintsugiRepairing'] as bool? ?? false,
      exploitedCves: [for (final cve in json['exploitedCves'] as List<dynamic>? ?? const []) cve.toString()],
    );

/// Reads a `PatchFailureRepairDraftDto` (`GET /api/admin/patch-failures/{id}/repair-draft`).
PatchFailureRepairDraft patchFailureRepairDraftFromJson(Map<String, dynamic> json) => PatchFailureRepairDraft(
      applicationName: json['applicationName'] as String? ?? '',
      platform: json['platform'] as String? ?? '',
      currentScript: json['currentScript'] as String?,
      currentScriptSigned: json['currentScriptSigned'] as bool? ?? false,
      candidateScript: json['candidateScript'] as String? ?? '',
      candidateNotes: json['candidateNotes'] as String?,
      candidateDraftedUtc: dateTimeRequiredFromJson(json['candidateDraftedUtc']),
    );

/// Reads the `{checked, resolved}` answer of `POST /api/admin/patch-failures/reverify`.
ReverifyResult reverifyResultFromJson(Map<String, dynamic> json) => ReverifyResult(
      checked: (json['checked'] as num?)?.toInt() ?? 0,
      resolved: (json['resolved'] as num?)?.toInt() ?? 0,
    );
