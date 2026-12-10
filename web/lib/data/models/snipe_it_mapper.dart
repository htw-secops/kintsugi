import '../../domain/entities/snipe_it.dart';

/// Reads Settings > Snipe-IT's wire shapes (IP-1136), mirrored by hand from `SnipeItSettingsDto`, `SnipeItRunReport`,
/// `SnipeItOptionsDto` and `SnipeItSyncStatusDto` (`src/Kintsugi.Application/SnipeIt/`), camelCase. Every field
/// defaults when absent, so an older server's answer reads as "nothing yet" rather than throwing.

SnipeItSettings snipeItSettingsFromJson(Map<String, dynamic> json) => SnipeItSettings(
      url: json['url'] as String?,
      hasToken: json['hasToken'] as bool? ?? false,
      isConnected: json['isConnected'] as bool? ?? false,
      enabled: json['enabled'] as bool? ?? false,
      dryRun: json['dryRun'] as bool? ?? true,
      allowNextRun: json['allowNextRun'] as bool? ?? false,
      autoIncrementTags: json['autoIncrementTags'] as bool? ?? false,
      newAssetStatusId: _int(json['newAssetStatusId']),
      laptopCategoryId: _int(json['laptopCategoryId']),
      desktopCategoryId: _int(json['desktopCategoryId']),
      tabletCategoryId: _int(json['tabletCategoryId']),
      fieldsetId: _int(json['fieldsetId']),
      fieldMap: {
        for (final entry in ((json['fieldMap'] as Map<String, dynamic>?) ?? const {}).entries)
          if (entry.value is String) entry.key: entry.value as String,
      },
      tabletPatterns: _strings(json['tabletPatterns']),
      facts: [
        for (final fact in (json['facts'] as List<dynamic>?) ?? const [])
          SnipeItFact((fact as Map<String, dynamic>)['key'] as String, fact['label'] as String),
      ],
      lastRunUtc: _date(json['lastRunUtc']),
      lastRun: json['lastRun'] is Map<String, dynamic> ? snipeItRunReportFromJson(json['lastRun'] as Map<String, dynamic>) : null,
    );

SnipeItRunReport snipeItRunReportFromJson(Map<String, dynamic> json) => SnipeItRunReport(
      atUtc: _date(json['atUtc']),
      dryRun: json['dryRun'] as bool? ?? false,
      succeeded: json['succeeded'] as bool? ?? false,
      error: json['error'] as String?,
      hosts: _int(json['hosts']) ?? 0,
      matched: _int(json['matched']) ?? 0,
      created: _int(json['created']) ?? 0,
      updated: _int(json['updated']) ?? 0,
      unchanged: _int(json['unchanged']) ?? 0,
      failed: _int(json['failed']) ?? 0,
      breaker: json['breaker'] is Map<String, dynamic> ? _breaker(json['breaker'] as Map<String, dynamic>) : null,
      skipped: [
        for (final skip in (json['skipped'] as List<dynamic>?) ?? const [])
          SnipeItSkip(
            (skip as Map<String, dynamic>)['hostname'] as String? ?? '',
            skip['serial'] as String? ?? '',
            skip['reason'] as String? ?? '',
          ),
      ],
      failures: _strings(json['failures']),
      warnings: _strings(json['warnings']),
      plan: [
        for (final entry in (json['plan'] as List<dynamic>?) ?? const [])
          SnipeItPlannedAsset(
            hostname: (entry as Map<String, dynamic>)['hostname'] as String? ?? '',
            serial: entry['serial'] as String? ?? '',
            assetId: _int(entry['assetId']),
            action: entry['action'] as String? ?? 'update',
            changes: [
              for (final change in (entry['changes'] as List<dynamic>?) ?? const [])
                SnipeItFieldChange(
                  (change as Map<String, dynamic>)['field'] as String? ?? '',
                  change['old'] as String?,
                  change['new'] as String?,
                ),
            ],
          ),
      ],
      planTruncated: json['planTruncated'] as bool? ?? false,
    );

SnipeItOptions snipeItOptionsFromJson(Map<String, dynamic> json) => SnipeItOptions(
      fields: [
        for (final field in (json['fields'] as List<dynamic>?) ?? const [])
          SnipeItCustomField(
            _int((field as Map<String, dynamic>)['id']) ?? 0,
            field['name'] as String? ?? '',
            field['dbColumnName'] as String? ?? '',
          ),
      ],
      statusLabels: _choices(json['statusLabels']),
      categories: _choices(json['categories']),
      fieldsets: _choices(json['fieldsets']),
    );

SnipeItSyncStatus snipeItSyncStatusFromJson(Map<String, dynamic> json) => SnipeItSyncStatus(
      running: json['running'] as bool? ?? false,
      startedUtc: _date(json['startedUtc']),
      completedUtc: _date(json['completedUtc']),
      message: json['message'] as String?,
    );

/// The PUT body of `UpdateSnipeItSettingsCommand`. A null token keeps the stored one.
Map<String, dynamic> snipeItSettingsUpdateToJson(SnipeItSettingsUpdate update) => {
      'url': update.url,
      'token': update.token,
      'enabled': update.enabled,
      'dryRun': update.dryRun,
      'autoIncrementTags': update.autoIncrementTags,
      'newAssetStatusId': update.newAssetStatusId,
      'laptopCategoryId': update.laptopCategoryId,
      'desktopCategoryId': update.desktopCategoryId,
      'tabletCategoryId': update.tabletCategoryId,
      'fieldsetId': update.fieldsetId,
      'fieldMap': update.fieldMap,
      'tabletPatterns': update.tabletPatterns,
    };

SnipeItBreaker _breaker(Map<String, dynamic> json) => SnipeItBreaker(
      changed: _int(json['changed']) ?? 0,
      matched: _int(json['matched']) ?? 0,
      limitPercent: _int(json['limitPercent']) ?? 10,
      tripped: json['tripped'] as bool? ?? false,
      overridden: json['overridden'] as bool? ?? false,
      creating: _int(json['creating']) ?? 0,
      hosts: _int(json['hosts']) ?? 0,
    );

List<SnipeItChoice> _choices(Object? json) => [
      for (final item in (json as List<dynamic>?) ?? const [])
        SnipeItChoice(_int((item as Map<String, dynamic>)['id']) ?? 0, item['name'] as String? ?? ''),
    ];

List<String> _strings(Object? json) => [for (final item in (json as List<dynamic>?) ?? const []) if (item is String) item];

int? _int(Object? value) => value is num ? value.toInt() : null;

DateTime? _date(Object? value) => value is String ? DateTime.tryParse(value) : null;
