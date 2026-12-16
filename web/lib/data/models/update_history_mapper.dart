import '../../core/network/json_reader.dart';
import '../../domain/entities/update_history.dart';

UpdateHistory updateHistoryFromJson(Map<String, dynamic> json) => UpdateHistory(
      hostname: json['hostname'] as String? ?? '',
      lastReportedUtc: dateTimeFromJson(json['lastReportedUtc']),
      retrying: json['retrying'] as bool? ?? false,
      autoRetry: json['autoRetry'] as bool? ?? true,
      retriesUsed: (json['retriesUsed'] as num?)?.toInt() ?? 0,
      maxRetries: (json['maxRetries'] as num?)?.toInt() ?? 0,
      nextRetryUtc: dateTimeFromJson(json['nextRetryUtc']),
      retryStopped: json['retryStopped'] as bool? ?? false,
      entries: [
        for (final entry in (json['entries'] as List<dynamic>? ?? const []).cast<Map<String, dynamic>>())
          UpdateHistoryEntry(
            occurredUtc: dateTimeFromJson(entry['occurredUtc'])!,
            title: entry['title'] as String? ?? '',
            isUninstall: entry['operation'] == 'Uninstall',
            result: enumFromJson(entry['result'], UpdateHistoryResult.values, UpdateHistoryResult.values.map((r) => r.name).toList(),
                UpdateHistoryResult.failed),
            errorCode: entry['errorCode'] as String?,
            causeTitle: entry['causeTitle'] as String?,
            explanation: entry['explanation'] as String?,
            suggestedFix: entry['suggestedFix'] as String?,
          ),
      ],
    );
