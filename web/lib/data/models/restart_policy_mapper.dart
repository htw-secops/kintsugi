import '../../core/network/json_reader.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/settings.dart';

/// Reads a `RestartPolicySettingsDto`. A treatment this client does not know (a newer server) reads as advance notice, the
/// gentler of the two: it still restarts, but at a time the person was told.
RestartPolicySettings restartPolicyFromJson(Map<String, dynamic> json) => RestartPolicySettings(
      deadlineHours: (json['deadlineHours'] as num?)?.toInt() ?? 72,
      quietHours: json['quietHours'] as String? ?? '22:00-05:00',
      snoozeOptions: stringListFromJson(json['snoozeOptions']),
      busyExtensionHours: (json['busyExtensionHours'] as num?)?.toInt() ?? 24,
      finalWarningMinutes: (json['finalWarningMinutes'] as num?)?.toInt() ?? 30,
      countdownMinutes: (json['countdownMinutes'] as num?)?.toInt() ?? 5,
      deferDuringCalls: json['deferDuringCalls'] as bool? ?? true,
      departmentRules: [
        for (final rule in (json['departmentRules'] as List? ?? const []).whereType<Map<String, dynamic>>())
          RestartDepartmentRule(
            department: rule['department'] as String? ?? '',
            treatment: enumFromJson(
              rule['treatment'],
              RestartTreatment.values,
              [for (final t in RestartTreatment.values) t.wireName],
              RestartTreatment.advanceNotice,
            ),
            deadlineHours: (rule['deadlineHours'] as num?)?.toInt(),
            advanceNoticeHours:
                (rule['advanceNoticeHours'] as num?)?.toInt() ?? RestartPolicySettings.defaultAdvanceNoticeHours,
          ),
      ],
      knownDepartments: stringListFromJson(json['knownDepartments']),
      // A rollout this client does not know (a newer server) reads as off, so saving from here never restarts more PCs
      // than the operator saw.
      rollout: enumFromJson(
        json['rollout'],
        RestartRollout.values,
        [for (final r in RestartRollout.values) r.wireName],
        RestartRollout.off,
      ),
      maxUptimeDays: (json['maxUptimeDays'] as num?)?.toInt() ?? 0,
    );

/// Writes an `UpdateRestartPolicySettingsCommand`. `knownDepartments` is not sent: it is the server's list.
Map<String, Object?> restartPolicyToJson(RestartPolicySettings settings) => {
      'deadlineHours': settings.deadlineHours,
      'quietHours': settings.quietHours,
      'snoozeOptions': settings.snoozeOptions,
      'busyExtensionHours': settings.busyExtensionHours,
      'finalWarningMinutes': settings.finalWarningMinutes,
      'countdownMinutes': settings.countdownMinutes,
      'deferDuringCalls': settings.deferDuringCalls,
      'rollout': settings.rollout.wireName,
      'maxUptimeDays': settings.maxUptimeDays,
      'departmentRules': [
        for (final rule in settings.departmentRules)
          {
            'department': rule.department,
            // The name, not an ordinal: this enum has a converter on the server.
            'treatment': rule.treatment.wireName,
            'deadlineHours': rule.deadlineHours,
            'advanceNoticeHours': rule.advanceNoticeHours,
          },
      ],
    };
