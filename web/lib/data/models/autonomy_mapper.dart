import '../../core/network/api_exception.dart';
import '../../core/network/json_reader.dart';
import '../../domain/entities/autonomy.dart';
import '../../domain/entities/fleet_coverage.dart';
import 'kev_coverage_mapper.dart';

AutonomyPeriod autonomyPeriodFromJson(Object? raw) => AutonomyPeriod.values.firstWhere(
      (p) => p.wire == raw,
      orElse: () => AutonomyPeriod.days30,
    );

int _int(Object? v) => (v as num?)?.toInt() ?? 0;
double _double(Object? v) => (v as num?)?.toDouble() ?? 0;

AutonomyCause _cause(Map<String, dynamic> j) => AutonomyCause(
      key: j['key'] as String? ?? '',
      title: j['title'] as String? ?? '',
      category: j['category'] as String? ?? 'Failure',
      measured: j['measured'] as bool? ?? false,
      devices: _int(j['devices']),
      deviceDays: _double(j['deviceDays']),
      sharePercent: _int(j['sharePercent']),
      explanation: j['explanation'] as String?,
      suggestedFix: j['suggestedFix'] as String?,
      patchNowConnected: _int(j['patchNowConnected']),
      patchNowOffline: _int(j['patchNowOffline']),
    );

AutonomyKpi _kpi(Map<String, dynamic> j) => AutonomyKpi(
      id: j['id'] as String? ?? '',
      category: j['category'] as String? ?? '',
      definition: j['definition'] as String? ?? '',
      direction: j['direction'] as String? ?? 'Information',
      isPercent: j['isPercent'] as bool? ?? false,
      green: _double(j['green']),
      amber: _double(j['amber']),
      value: _double(j['value']),
      numerator: _int(j['numerator']),
      denominator: _int(j['denominator']),
      status: j['status'] as String? ?? 'I',
      prior: (j['prior'] as num?)?.toDouble(),
      delta: (j['delta'] as num?)?.toDouble(),
    );

AutonomyDevice autonomyDeviceFromJson(Map<String, dynamic> j) => AutonomyDevice(
      hostId: j['hostId'] as String? ?? '',
      hostname: j['hostname'] as String? ?? '',
      detail: j['detail'] as String? ?? '',
      connected: j['connected'] as bool? ?? false,
      patchNowEligible: j['patchNowEligible'] as bool? ?? false,
    );

AutonomyDevicesPage autonomyDevicesPageFromJson(Map<String, dynamic> j) => AutonomyDevicesPage(
      total: _int(j['total']),
      items: listFromJson(j['items'], autonomyDeviceFromJson),
    );

AutonomyPatchNowResult autonomyPatchNowResultFromJson(Map<String, dynamic> j) => AutonomyPatchNowResult(
      started: _int(j['started']),
      queuedOffline: _int(j['queuedOffline']),
      notRequested: stringListFromJson(j['notRequested']),
    );

AutonomyDeviceHealth _health(Object? raw) {
  if (raw is! Map<String, dynamic>) return AutonomyDeviceHealth.none;
  return AutonomyDeviceHealth(
    unstable: _int(raw['unstable']),
    watch: _int(raw['watch']),
    items: listFromJson(
      raw['items'],
      (j) => AutonomyHealthDevice(
        hostId: j['hostId'] as String? ?? '',
        hostname: j['hostname'] as String? ?? '',
        status: j['status'] as String? ?? 'Watch',
        why: j['why'] as String? ?? '',
        lastEventUtc: dateTimeFromJson(j['lastEventUtc']),
        warrantyEndsUtc: dateTimeFromJson(j['warrantyEndsUtc']),
      ),
    ),
  );
}

AutonomyAiCost? _aiCost(Object? raw) {
  if (raw is! Map<String, dynamic>) return null;
  return AutonomyAiCost(
    totalUsd: _double(raw['totalUsd']),
    calls: _int(raw['calls']),
    topApplications: listFromJson(
      raw['topApplications'],
      (j) => AutonomyAiApplication(
        subject: j['subject'] as String? ?? '',
        calls: _int(j['calls']),
        tokens: _int(j['tokens']),
        costUsd: _double(j['costUsd']),
      ),
    ),
  );
}

/// Reads an `AutonomyDto`. Hand-mirrored — see `.claude/rules/hand-mirrored-dtos.md`.
Autonomy autonomyFromJson(Map<String, dynamic> json) {
  final patches = json['patches'] as Map<String, dynamic>? ?? const {};
  return Autonomy(
    period: autonomyPeriodFromJson(json['period']),
    fromUtc: dateTimeRequiredFromJson(json['fromUtc']),
    toUtc: dateTimeRequiredFromJson(json['toUtc']),
    month: json['month'] as String?,
    historyStartsUtc: dateTimeFromJson(json['historyStartsUtc']),
    hostsWithEvents: _int(json['hostsWithEvents']),
    totalHosts: _int(json['totalHosts']),
    devicesDelayed: _int(json['devicesDelayed']),
    totalDeviceDays: _double(json['totalDeviceDays']),
    patches: AutonomyPatches(
      total: _int(patches['total']),
      ownSchedule: _int(patches['ownSchedule']),
      adminStarted: _int(patches['adminStarted']),
    ),
    buckets: listFromJson(
      json['buckets'],
      (j) => AutonomyBucket(startUtc: dateTimeRequiredFromJson(j['startUtc']), own: _int(j['own']), admin: _int(j['admin'])),
    ),
    months: listFromJson(
      json['months'],
      (j) => AutonomyMonth(month: j['month'] as String? ?? '', own: _int(j['own']), admin: _int(j['admin'])),
    ),
    causes: listFromJson(json['causes'], _cause),
    kpis: listFromJson(json['kpis'], _kpi),
    kpiHistory: listFromJson(
      json['kpiHistory'],
      (j) => AutonomyKpiHistory(
        id: j['id'] as String? ?? '',
        points: listFromJson(
          j['points'],
          (p) => AutonomyKpiPoint(dateUtc: dateTimeRequiredFromJson(p['dateUtc']), value: _double(p['value'])),
        ),
      ),
    ),
    deviceHealth: _health(json['deviceHealth']),
    aiCost: _aiCost(json['aiCost']),
    events: listFromJson(
      json['events'],
      (j) => AutonomyEvent(
        occurredUtc: dateTimeRequiredFromJson(j['occurredUtc']),
        kind: j['kind'] as String? ?? '',
        subject: j['subject'] as String? ?? '',
        hostname: j['hostname'] as String? ?? '',
        actor: j['actor'] as String?,
        count: _int(j['count']) == 0 ? 1 : _int(j['count']),
      ),
    ),
  );
}

KevBacklogPoint? _kevPoint(Object? j) {
  if (j is! Map<String, dynamic>) return null;
  final date = _optDate(j['dateUtc']);
  if (date == null ||
      j['devicesOpen'] is! int ||
      j['overdue'] is! int ||
      j['withinTarget'] is! int ||
      j['dueWithin24Hours'] is! int) {
    return null;
  }
  return KevBacklogPoint(
    // Kept in UTC: it is a calendar day, and `dateTimeFromJson` converts to local time, which would move it a day in some zones.
    dateUtc: date,
    coverage: kevCoverageFromJson(j['coverage']),
    devicesOpen: _int(j['devicesOpen']),
    withinTarget: _int(j['withinTarget']),
    overdue: _int(j['overdue']),
    dueWithin24Hours: _int(j['dueWithin24Hours']),
    overdueNotSeen7Days: _int(j['overdueNotSeen7Days']),
    topCveId: j['topCveId'] as String?,
    topCveDevices: _int(j['topCveDevices']),
  );
}

List<ExposedDevice>? _exposedDevices(Object? raw, int total) {
  if (raw is! List || raw.length > total || raw.isEmpty != (total == 0)) return null;
  final devices = <ExposedDevice>[];
  for (final row in raw) {
    if (row is! Map<String, dynamic>) return null;
    final id = row['hostId'];
    final hostname = row['hostname'];
    final count = row['exploitedCveCount'];
    if (id is! String || id.isEmpty || hostname is! String || count is! int || count < 1) return null;
    devices.add(ExposedDevice(hostId: id, hostname: hostname, exploitedCveCount: count));
  }
  return devices;
}

// Mirrors KevBacklogSnapshot.NativeBasis. Older figures used a different clock and target.
const _kevBasis = 'kintsugi-detection-48h-v1';

/// A missing list or a legacy response cannot certify that no devices are affected.
MostExposedDevices exposedDevicesFromJson(Map<String, dynamic> j) {
  final total = j['totalDevices'];
  final devices = total is int ? _exposedDevices(j['devices'], total) : null;
  final synced = _optDate(j['syncedAtUtc']);
  final expiry = _optDate(j['validUntilUtc']);
  if (j['basis'] != _kevBasis || total is! int || devices == null || synced == null || expiry == null ||
      !expiry.isAfter(synced) || !expiry.isAfter(DateTime.now().toUtc())) {
    throw const ApiException('Waiting for a current Kintsugi KEV assessment.');
  }
  return MostExposedDevices(devices: devices, totalDevices: total, validUntilUtc: expiry);
}

/// Reads a `KevBacklogDto`. Never mix two policies in one chart.
KevBacklog kevBacklogFromJson(Map<String, dynamic> j) {
  if (j['basis'] != _kevBasis) return const KevBacklog(series: [], today: null, target: '');
  final synced = _optDate(j['syncedAtUtc']);
  final expiry = _optDate(j['validUntilUtc']);
  final today = synced != null && expiry != null && expiry.isAfter(synced) ? _kevPoint(j['today']) : null;
  return KevBacklog(
    coverage: kevCoverageFromJson(j['coverage']),
    series: [for (final p in (j['series'] as List<dynamic>? ?? const [])) ?_kevPoint(p)],
    today: today,
    topDevices: today == null ? null : _exposedDevices(j['topDevices'], today.devicesOpen),
    syncedAtUtc: synced,
    validUntilUtc: expiry,
    target: j['target'] as String? ?? '',
  );
}

/// A plain date such as `2026-12-31` (the server's `DateOnly`), kept as that calendar day at UTC midnight. Reading it as local
/// midnight and calling `toUtc` moved it back a day east of UTC, and the edit form then saved the earlier day.
DateTime? _optCalendarDate(Object? v) {
  final d = v is String ? DateTime.tryParse(v) : null;
  return d == null ? null : DateTime.utc(d.year, d.month, d.day);
}

DateTime? _eolDate(Object? v) => v is String ? DateTime.tryParse(v) : null;

EndOfLifeReport endOfLifeReportFromJson(Map<String, dynamic> j) => EndOfLifeReport(
      asOfUtc: _eolDate(j['asOfUtc'])?.toUtc() ?? DateTime.fromMillisecondsSinceEpoch(0, isUtc: true),
      sourceFetchedUtc: _eolDate(j['sourceFetchedUtc'])?.toUtc(),
      devicesChecked: _int(j['devicesChecked']),
      devicesEndOfLife: _int(j['devicesEndOfLife']),
      devicesEndingSoon: _int(j['devicesEndingSoon']),
      devicesUnknown: _int(j['devicesUnknown']),
      sourceNote: j['sourceNote'] as String? ?? '',
      rows: [
        for (final r in (j['rows'] as List<dynamic>? ?? const []).cast<Map<String, dynamic>>())
          EndOfLifeRow(
            operatingSystem: r['operatingSystem'] as String? ?? '',
            devices: _int(r['devices']),
            // A word this client does not know reads as Unknown, never as supported.
            status: const {'EndOfLife', 'EndsSoon', 'Supported'}.contains(r['status']) ? r['status'] as String : 'Unknown',
            endOfLife: _eolDate(r['endOfLife']),
            note: r['note'] as String?,
          ),
      ],
    );

DateTime? _optDate(Object? v) => v is String ? DateTime.tryParse(v)?.toUtc() : null;

ExposureBand _band(Map<String, dynamic> j) => ExposureBand(label: j['label'] as String? ?? '', count: _int(j['count']));

/// Reads an `ExposureReportDto`.
ExposureReport exposureReportFromJson(Map<String, dynamic> j) {
  if (j['basis'] != _kevBasis) throw const ApiException('The KEV policy has changed. Reload the dashboard.');
  final asOf = _optDate(j['asOfUtc']);
  if (asOf == null || j['devicesOpen'] is! int || j['devicesPastTarget'] is! int || j['cvesOpen'] is! int || j['deviceCvePairs'] is! int) {
    throw const ApiException('The KEV report is incomplete.');
  }
  return ExposureReport(
      coverage: kevCoverageFromJson(j['coverage']),
      asOfUtc: asOf,
      devicesOpen: _int(j['devicesOpen']),
      devicesPastTarget: _int(j['devicesPastTarget']),
      cvesOpen: _int(j['cvesOpen']),
      deviceCvePairs: _int(j['deviceCvePairs']),
      oldestListedUtc: _optDate(j['oldestListedUtc']),
      newestListedUtc: _optDate(j['newestListedUtc']),
      oldestFirstSeenUtc: _optDate(j['oldestFirstSeenUtc']),
      newestFirstSeenUtc: _optDate(j['newestFirstSeenUtc']),
      ageBands: [for (final b in (j['ageBands'] as List<dynamic>? ?? const [])) _band(b as Map<String, dynamic>)],
      severityBands: [for (final b in (j['severityBands'] as List<dynamic>? ?? const [])) _band(b as Map<String, dynamic>)],
      cvesWithoutOwner: _int(j['cvesWithoutOwner']),
      cvesPastTarget: _int(j['cvesPastTarget']),
      zeroByUtc: _optDate(j['zeroByUtc']),
      zeroByNote: j['zeroByNote'] as String? ?? '',
      rows: [
        for (final r in (j['rows'] as List<dynamic>? ?? const []))
          ExposureRow(
            cveId: (r as Map<String, dynamic>)['cveId'] as String? ?? '',
            cvssScore: (r['cvssScore'] as num?)?.toDouble(),
            severity: r['severity'] as String? ?? '',
            listedUtc: _optDate(r['listedUtc']),
            dueUtc: _optDate(r['dueUtc']),
            devices: _int(r['devices']),
            firstSeenUtc: _optDate(r['firstSeenUtc']),
            owner: r['owner'] as String?,
            targetDate: _optCalendarDate(r['targetDate']),
            interimControl: r['interimControl'] as String?,
          ),
      ],
    );
}

WindowsUpdateDevice _windowsUpdateDevice(Map<String, dynamic> j) => WindowsUpdateDevice(
      hostId: j['hostId'] as String? ?? '',
      hostname: j['hostname'] as String? ?? '',
      online: j['online'] as bool? ?? false,
      state: j['state'] as String? ?? 'cannot-tell',
      reason: j['reason'] as String? ?? '',
      daysBehind: (j['daysBehind'] as num?)?.toInt(),
      nextStep: j['nextStep'] as String? ?? '',
    );

/// Reads a `WindowsUpdateStatusDto`.
WindowsUpdateStatus windowsUpdateStatusFromJson(Map<String, dynamic> j) => WindowsUpdateStatus(
      latestReleaseUtc: _optDate(j['latestReleaseUtc']),
      daysSinceRelease: _int(j['daysSinceRelease']),
      onlinePcs: _int(j['onlinePcs']),
      current: _int(j['current']),
      updateFailed: _int(j['updateFailed']),
      updatedLast24Hours: _int(j['updatedLast24Hours']),
      dueSoon: _int(j['dueSoon']),
      behind: _int(j['behind']),
      restartPending: _int(j['restartPending']),
      oldBuild: _int(j['oldBuild']),
      cannotTell: _int(j['cannotTell']),
      offlineBehind: _int(j['offlineBehind']),
      graceDays: _int(j['graceDays']),
      devicesTotal: _int(j['devicesTotal']),
      devices: [for (final d in (j['devices'] as List<dynamic>? ?? const [])) _windowsUpdateDevice(d as Map<String, dynamic>)],
    );

SystemUpdateDevice _systemUpdateDevice(Map<String, dynamic> j) => SystemUpdateDevice(
      hostId: j['hostId'] as String? ?? '',
      hostname: j['hostname'] as String? ?? '',
      online: j['online'] as bool? ?? false,
      state: j['state'] as String? ?? 'cannot-tell',
      reason: j['reason'] as String? ?? '',
      daysBehind: (j['daysBehind'] as num?)?.toInt(),
      nextStep: j['nextStep'] as String? ?? '',
    );

/// Reads a `SystemUpdateStatusDto`.
SystemUpdateStatus systemUpdateStatusFromJson(Map<String, dynamic> j) => SystemUpdateStatus(
      system: j['system'] as String? ?? '',
      onlineDevices: _int(j['onlineDevices']),
      current: _int(j['current']),
      updateFailed: _int(j['updateFailed']),
      updatedLast24Hours: _int(j['updatedLast24Hours']),
      dueSoon: _int(j['dueSoon']),
      behind: _int(j['behind']),
      restartPending: _int(j['restartPending']),
      cannotTell: _int(j['cannotTell']),
      offlineBehind: _int(j['offlineBehind']),
      graceHours: _int(j['graceHours']),
      devicesTotal: _int(j['devicesTotal']),
      devices: [for (final d in (j['devices'] as List<dynamic>? ?? const [])) _systemUpdateDevice(d as Map<String, dynamic>)],
    );

// --- The Coverage panel (IP-1320), `CoverageDto` ---------------------------------------------------------------------------

DateTime? _utc(Object? v) => v is String ? DateTime.tryParse(v)?.toUtc() : null;
String? _str(Object? v) => v is String && v.trim().isNotEmpty ? v : null;

CoverageList<T> _coverageList<T>(Object? raw, T Function(Map<String, dynamic>) item) {
  if (raw is! Map<String, dynamic>) return CoverageList<T>();
  return CoverageList<T>(
    count: _int(raw['count']),
    truncated: raw['truncated'] as bool? ?? false,
    items: [for (final e in (raw['items'] as List<dynamic>? ?? const [])) if (e is Map<String, dynamic>) item(e)],
  );
}

CoverageHost _coverageHost(Map<String, dynamic> j) => CoverageHost(
      hostId: j['hostId'] as String? ?? '',
      hostname: j['hostname'] as String? ?? '',
      serial: j['serial'] as String? ?? '',
      platform: _str(j['platform']),
      word: _str(j['word']),
      reason: _str(j['reason']),
      lastSeenUtc: _utc(j['lastSeenUtc']),
    );

/// Reads `CoverageDto`. A list an older or newer server leaves out reads as empty, never as an error: the panel loads on its own
/// and must not take the rest of the page with it.
FleetCoverage fleetCoverageFromJson(Map<String, dynamic> json) => FleetCoverage(
      crowdStrikeAvailable: json['crowdStrikeAvailable'] as bool? ?? false,
      crowdStrikePulledUtc: _utc(json['crowdStrikePulledUtc']),
      snipePulledUtc: _utc(json['snipePulledUtc']),
      inCrowdStrikeNotKintsugi: _coverageList(
        json['inCrowdStrikeNotKintsugi'],
        (j) => CoverageDevice(
          hostname: _str(j['hostname']),
          serial: _str(j['serial']),
          platform: _str(j['platform']),
          productType: _str(j['productType']),
          lastSeenUtc: _utc(j['lastSeenUtc']),
          agentVersion: _str(j['agentVersion']),
        ),
      ),
      inKintsugiNotCrowdStrike: _coverageList(json['inKintsugiNotCrowdStrike'], _coverageHost),
      notInSnipe: _coverageList(json['notInSnipe'], _coverageHost),
      retiredButOnline: _coverageList(
        json['retiredButOnline'],
        (j) => CoverageRetiredHost(
          hostId: j['hostId'] as String? ?? '',
          hostname: j['hostname'] as String? ?? '',
          serial: j['serial'] as String? ?? '',
          snipeStatus: _str(j['snipeStatus']),
          assetTag: _str(j['assetTag']),
          link: _str(j['link']),
          lastSeenUtc: _utc(j['lastSeenUtc']),
        ),
      ),
      deployedNotInKintsugi: _coverageList(
        json['deployedNotInKintsugi'],
        (j) => CoverageSnipeAsset(
          assetTag: _str(j['assetTag']),
          serial: _str(j['serial']),
          model: _str(j['model']),
          status: _str(j['status']),
          link: _str(j['link']),
          reason: _str(j['reason']),
        ),
      ),
    );
