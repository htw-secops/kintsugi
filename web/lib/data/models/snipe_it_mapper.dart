import '../../domain/entities/snipe_it.dart';

/// Reads Settings > Snipe-IT's wire shapes (IP-1136, IP-1137), mirrored by hand from `SnipeItSettingsDto`,
/// `SnipeItRunReport` (with `SnipeItMonitorSummary` and, since IP-1138, `SnipeItNotInSnipe`), `SnipeItOptionsDto`, `SnipeItSyncStatusDto` and
/// `SnipeItOfficeNetworkPaste` (`src/Kintsugi.Application/SnipeIt/`, `src/Kintsugi.Domain/Entities/SnipeItOfficeNetwork.cs`),
/// camelCase. Every field
/// defaults when absent, so an older server's answer reads as "nothing yet" rather than throwing.

SnipeItSettings snipeItSettingsFromJson(Map<String, dynamic> json) => SnipeItSettings(
      url: json['url'] as String?,
      hasToken: json['hasToken'] as bool? ?? false,
      isConnected: json['isConnected'] as bool? ?? false,
      enabled: json['enabled'] as bool? ?? false,
      dryRun: json['dryRun'] as bool? ?? true,
      allowNextRun: json['allowNextRun'] as bool? ?? false,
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
      monitorCategoryId: _int(json['monitorCategoryId']),
      monitorFieldsetId: _int(json['monitorFieldsetId']),
      monitorStatusId: _int(json['monitorStatusId']),
      monitorTagPrefix: json['monitorTagPrefix'] as String?,
      monitorUserColumn: json['monitorUserColumn'] as String?,
      officeNetworks: _networks(json['officeNetworks']),
      officeAddressesSaved: json['officeAddressesSaved'] as bool? ?? false,
    );

/// The answer to `POST …/office-networks/parse`.
SnipeItOfficeNetworkPaste snipeItOfficeNetworkPasteFromJson(Map<String, dynamic> json) => SnipeItOfficeNetworkPaste(
      _networks(json['networks']),
      [
        for (final line in (json['refused'] as List<dynamic>?) ?? const [])
          SnipeItRefusedLine(
            _int((line as Map<String, dynamic>)['lineNumber']) ?? 0,
            line['line'] as String? ?? '',
            line['reason'] as String? ?? '',
          ),
      ],
    );

List<SnipeItOfficeNetwork> _networks(Object? json) => [
      for (final entry in (json as List<dynamic>?) ?? const [])
        if (entry is Map<String, dynamic> && entry['network'] is String && _int(entry['locationId']) != null)
          SnipeItOfficeNetwork(entry['network'] as String, _int(entry['locationId'])!, entry['locationName'] as String?),
    ];

Map<String, dynamic> _networkToJson(SnipeItOfficeNetwork n) =>
    {'network': n.network, 'locationId': n.locationId, 'locationName': n.locationName};

SnipeItRunReport snipeItRunReportFromJson(Map<String, dynamic> json) => SnipeItRunReport(
      atUtc: _date(json['atUtc']),
      dryRun: json['dryRun'] as bool? ?? false,
      succeeded: json['succeeded'] as bool? ?? false,
      error: json['error'] as String?,
      hosts: _int(json['hosts']) ?? 0,
      matched: _int(json['matched']) ?? 0,
      notInSnipe: _int(json['notInSnipe']) ?? 0,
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
            skip['kind'] as String? ?? 'pc',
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
            kind: entry['kind'] as String? ?? 'pc',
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
      monitors: json['monitors'] is Map<String, dynamic> ? _monitors(json['monitors'] as Map<String, dynamic>) : null,
      notInSnipeHosts: [
        for (final entry in (json['notInSnipeHosts'] as List<dynamic>?) ?? const [])
          if (entry is Map<String, dynamic>)
            SnipeItNotInSnipe(
              entry['hostname'] as String? ?? '',
              entry['serial'] as String? ?? '',
              _date(entry['lastSeenUtc']),
            ),
      ],
      statusCounts: {
        if (json['statusCounts'] is Map<String, dynamic>)
          for (final entry in (json['statusCounts'] as Map<String, dynamic>).entries) entry.key: _int(entry.value) ?? 0,
      },
      statusHosts: [
        for (final entry in (json['statusHosts'] as List<dynamic>?) ?? const [])
          if (entry is Map<String, dynamic>)
            SnipeItHostStatus(
              entry['hostname'] as String? ?? '',
              entry['serial'] as String? ?? '',
              entry['status'] as String? ?? '',
              _date(entry['lastSeenUtc']),
            ),
      ],
    );

SnipeItMonitorSummary _monitors(Map<String, dynamic> json) => SnipeItMonitorSummary(
      note: json['note'] as String?,
      hostsInOffice: _int(json['hostsInOffice']) ?? 0,
      hostsNotInOffice: _int(json['hostsNotInOffice']) ?? 0,
      monitors: _int(json['monitors']) ?? 0,
      matched: _int(json['matched']) ?? 0,
      created: _int(json['created']) ?? 0,
      updated: _int(json['updated']) ?? 0,
      checkedOut: _int(json['checkedOut']) ?? 0,
      unchanged: _int(json['unchanged']) ?? 0,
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
      locations: _choices(json['locations']),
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
      'laptopCategoryId': update.laptopCategoryId,
      'desktopCategoryId': update.desktopCategoryId,
      'tabletCategoryId': update.tabletCategoryId,
      'fieldsetId': update.fieldsetId,
      'fieldMap': update.fieldMap,
      'tabletPatterns': update.tabletPatterns,
      'monitorCategoryId': update.monitorCategoryId,
      'monitorFieldsetId': update.monitorFieldsetId,
      'monitorStatusId': update.monitorStatusId,
      'monitorTagPrefix': update.monitorTagPrefix,
      'monitorUserColumn': update.monitorUserColumn,
      'officeNetworks': [for (final n in update.officeNetworks) _networkToJson(n)],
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
