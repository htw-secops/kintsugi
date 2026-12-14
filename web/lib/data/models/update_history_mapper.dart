import '../../core/network/json_reader.dart';
import '../../domain/entities/update_history.dart';

UpdateHistory updateHistoryFromJson(Map<String, dynamic> json) => UpdateHistory(
      hostname: json['hostname'] as String? ?? '',
      lastReportedUtc: dateTimeFromJson(json['lastReportedUtc']),
      entries: [
        for (final entry in (json['entries'] as List<dynamic>? ?? const []).cast<Map<String, dynamic>>())
          UpdateHistoryEntry(
            occurredUtc: dateTimeFromJson(entry['occurredUtc'])!,
            title: entry['title'] as String? ?? '',
            isUninstall: entry['operation'] == 'Uninstall',
            result: enumFromJson(entry['result'], UpdateHistoryResult.values, UpdateHistoryResult.values.map((r) => r.name).toList(),
                UpdateHistoryResult.failed),
            errorCode: entry['errorCode'] as String?,
          ),
      ],
    );
