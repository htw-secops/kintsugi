import 'package:equatable/equatable.dart';

import 'kev_coverage.dart';

/// Which period the Autonomy page shows. The wire values are `7d`, `30d` and `month`.
enum AutonomyPeriod {
  days7('7d', 'Last 7 days'),
  days30('30d', 'Last 30 days'),
  month('month', 'By month');

  const AutonomyPeriod(this.wire, this.label);

  final String wire;
  final String label;
}

class AutonomyPatches extends Equatable {
  const AutonomyPatches({required this.total, required this.ownSchedule, required this.adminStarted});

  final int total;

  /// Patches that ran on the host's own schedule. Never "the host decided": a patch result does not
  /// say whether the run was scheduled or forced, so this is everything an administrator did not
  /// start with Patch now. See `AutonomyPatchClassifier`.
  final int ownSchedule;
  final int adminStarted;

  int percent(int part) => total == 0 ? 0 : (part * 100 / total).round();

  @override
  List<Object?> get props => [total, ownSchedule, adminStarted];
}

class AutonomyBucket extends Equatable {
  const AutonomyBucket({required this.startUtc, required this.own, required this.admin});

  final DateTime startUtc;
  final int own;
  final int admin;

  int get total => own + admin;

  @override
  List<Object?> get props => [startUtc, own, admin];
}

class AutonomyMonth extends Equatable {
  const AutonomyMonth({required this.month, required this.own, required this.admin});

  /// "2026-11".
  final String month;
  final int own;
  final int admin;

  int get total => own + admin;

  @override
  List<Object?> get props => [month, own, admin];
}

class AutonomyCause extends Equatable {
  const AutonomyCause({
    required this.key,
    required this.title,
    required this.category,
    required this.measured,
    required this.devices,
    required this.deviceDays,
    required this.sharePercent,
    required this.explanation,
    required this.suggestedFix,
    required this.patchNowConnected,
    required this.patchNowOffline,
  });

  /// Fixed: "disconnected", "restart", "maintenance", "held-battery", "held-disk", "patch-now-unclaimed", "feature-upgrade-retry", or "failure:" plus the cause.
  final String key;
  final String title;

  /// "Disconnected", "Restart", "Maintenance" or "Failure".
  final String category;

  /// False when Kintsugi cannot see this kind, so an empty row is not read as good news.
  final bool measured;
  final int devices;

  /// Days of waiting added over every device in it: how much it slows patching down.
  final double deviceDays;
  final int sharePercent;
  final String? explanation;
  final String? suggestedFix;

  /// Windows devices Patch now can start right now, and ones that would take it when they check in.
  final int patchNowConnected;
  final int patchNowOffline;

  bool get isFailure => category == 'Failure';
  bool get canPatchNow => patchNowConnected + patchNowOffline > 0;

  @override
  List<Object?> get props => [
        key, title, category, measured, devices, deviceDays, sharePercent, explanation, suggestedFix,
        patchNowConnected, patchNowOffline,
      ];
}

/// One key figure against its band. Mirrors `AutonomyKpiDto`. The bands are fixed.
class AutonomyKpi extends Equatable {
  const AutonomyKpi({
    required this.id,
    required this.category,
    required this.definition,
    required this.direction,
    required this.isPercent,
    required this.green,
    required this.amber,
    required this.value,
    required this.numerator,
    required this.denominator,
    required this.status,
    required this.prior,
    required this.delta,
  });

  final String id;
  final String category;
  final String definition;

  /// "LowerIsBetter", "HigherIsBetter" or "Information".
  final String direction;
  final bool isPercent;
  final double green;
  final double amber;
  final double value;
  final int numerator;
  final int denominator;

  /// "G", "A", "R", or "I" for a figure with no band.
  final String status;
  final double? prior;
  final double? delta;

  bool get isInformation => direction == 'Information';

  @override
  List<Object?> get props => [
        id, category, definition, direction, isPercent, green, amber, value, numerator, denominator,
        status, prior, delta,
      ];
}

class AutonomyKpiPoint extends Equatable {
  const AutonomyKpiPoint({required this.dateUtc, required this.value});

  final DateTime dateUtc;
  final double value;

  @override
  List<Object?> get props => [dateUtc, value];
}

class AutonomyKpiHistory extends Equatable {
  const AutonomyKpiHistory({required this.id, required this.points});

  final String id;
  final List<AutonomyKpiPoint> points;

  @override
  List<Object?> get props => [id, points];
}

/// One device that shut down by itself or logged hardware errors. Mirrors `AutonomyHealthDeviceDto`.
class AutonomyHealthDevice extends Equatable {
  const AutonomyHealthDevice({
    required this.hostId,
    required this.hostname,
    required this.status,
    required this.why,
    required this.lastEventUtc,
    this.warrantyEndsUtc,
  });

  final String hostId;
  final String hostname;

  /// "Unstable" or "Watch". A healthy device is not listed.
  final String status;

  /// The counts that put it there, in words.
  final String why;
  final DateTime? lastEventUtc;

  /// From the server's HP / Microsoft lookup by serial number (Settings > Warranty). Null until one finds it.
  final DateTime? warrantyEndsUtc;

  bool get isUnstable => status == 'Unstable';

  @override
  List<Object?> get props => [hostId, hostname, status, why, lastEventUtc, warrantyEndsUtc];
}

/// Devices that shut down by themselves or logged hardware errors, read from each operating system's own
/// log. The counts are the whole fleet's; [items] are the worst few, so the page does not grow with it.
class AutonomyDeviceHealth extends Equatable {
  const AutonomyDeviceHealth({required this.unstable, required this.watch, required this.items});

  static const none = AutonomyDeviceHealth(unstable: 0, watch: 0, items: []);

  final int unstable;
  final int watch;
  final List<AutonomyHealthDevice> items;

  @override
  List<Object?> get props => [unstable, watch, items];
}

class AutonomyEvent extends Equatable {
  const AutonomyEvent({
    required this.occurredUtc,
    required this.kind,
    required this.subject,
    required this.hostname,
    required this.actor,
    required this.count,
  });

  final DateTime occurredUtc;
  final String kind;
  final String subject;
  final String hostname;
  final String? actor;
  final int count;

  @override
  List<Object?> get props => [occurredUtc, kind, subject, hostname, actor, count];
}

class AutonomyDevice extends Equatable {
  const AutonomyDevice({
    required this.hostId,
    required this.hostname,
    required this.detail,
    required this.connected,
    required this.patchNowEligible,
  });

  final String hostId;
  final String hostname;
  final String detail;
  final bool connected;
  final bool patchNowEligible;

  @override
  List<Object?> get props => [hostId, hostname, detail, connected, patchNowEligible];
}

class AutonomyDevicesPage extends Equatable {
  const AutonomyDevicesPage({required this.total, required this.items});

  final int total;
  final List<AutonomyDevice> items;

  @override
  List<Object?> get props => [total, items];
}

class AutonomyPatchNowResult extends Equatable {
  const AutonomyPatchNowResult({required this.started, required this.queuedOffline, required this.notRequested});

  final int started;
  final int queuedOffline;
  final List<String> notRequested;

  @override
  List<Object?> get props => [started, queuedOffline, notRequested];
}

/// Everything the Autonomy page shows. Mirrors `AutonomyDto`.
/// What the AI cost over the report's period. Mirrors `AutonomyAiCostDto`.
class AutonomyAiCost extends Equatable {
  const AutonomyAiCost({required this.totalUsd, required this.calls, required this.topApplications});

  final double totalUsd;
  final int calls;

  /// Up to three, dearest first.
  final List<AutonomyAiApplication> topApplications;

  @override
  List<Object?> get props => [totalUsd, calls, topApplications];
}

class AutonomyAiApplication extends Equatable {
  const AutonomyAiApplication({required this.subject, required this.calls, required this.tokens, required this.costUsd});

  final String subject;
  final int calls;
  final int tokens;
  final double costUsd;

  @override
  List<Object?> get props => [subject, calls, tokens, costUsd];
}

class Autonomy extends Equatable {
  const Autonomy({
    required this.period,
    required this.fromUtc,
    required this.toUtc,
    required this.month,
    required this.historyStartsUtc,
    required this.hostsWithEvents,
    required this.totalHosts,
    required this.devicesDelayed,
    required this.totalDeviceDays,
    required this.patches,
    required this.buckets,
    required this.months,
    required this.causes,
    required this.kpis,
    required this.kpiHistory,
    required this.events,
    this.deviceHealth = AutonomyDeviceHealth.none,
    this.aiCost,
  });

  final AutonomyPeriod period;
  final DateTime fromUtc;
  final DateTime toUtc;
  final String? month;
  final DateTime? historyStartsUtc;
  final int hostsWithEvents;
  final int totalHosts;
  final int devicesDelayed;
  final double totalDeviceDays;
  final AutonomyPatches patches;
  final List<AutonomyBucket> buckets;
  final List<AutonomyMonth> months;
  final List<AutonomyCause> causes;
  final List<AutonomyKpi> kpis;
  final List<AutonomyKpiHistory> kpiHistory;
  final List<AutonomyEvent> events;
  final AutonomyDeviceHealth deviceHealth;

  /// Null from a server that does not report it; the report then leaves its cost section out.
  final AutonomyAiCost? aiCost;

  List<AutonomyKpiPoint> historyOf(String kpiId) =>
      kpiHistory.where((h) => h.id == kpiId).expand((h) => h.points).toList();

  int get failedDevices => kpis.where((k) => k.id == 'failures.open_failure_devices').map((k) => k.numerator).firstOrNull ?? 0;

  @override
  List<Object?> get props => [
        period, fromUtc, toUtc, month, historyStartsUtc, hostsWithEvents, totalHosts, devicesDelayed,
        totalDeviceDays, patches, buckets, months, causes, kpis, kpiHistory, events, deviceHealth, aiCost,
      ];
}

/// One day of the KEV backlog: devices with an exploited (CISA KEV) CVE still open. Mirrors `KevBacklogPointDto`.
class KevBacklogPoint extends Equatable {
  const KevBacklogPoint({
    required this.dateUtc,
    required this.devicesOpen,
    required this.withinTarget,
    required this.overdue,
    required this.dueWithin24Hours,
    required this.overdueNotSeen7Days,
    required this.topCveId,
    required this.topCveDevices,
    this.coverage,
  });

  final DateTime dateUtc;
  final int devicesOpen;
  final int withinTarget;
  final int overdue;

  /// Still within target, with at most 24 hours left.
  final int dueWithin24Hours;

  /// Overdue devices not seen for 7 days or more, which patching cannot reach while they are off.
  final int overdueNotSeen7Days;

  /// The open exploited CVE on the most devices that day, and how many.
  final String? topCveId;
  final int topCveDevices;
  final KevCoverage? coverage;

  @override
  List<Object?> get props => [
    dateUtc,
    devicesOpen,
    withinTarget,
    overdue,
    dueWithin24Hours,
    overdueNotSeen7Days,
    topCveId,
    topCveDevices,
    coverage,
  ];
}

/// A device with exploited (KEV) CVEs open. Mirrors `MostExposedDeviceDto`.
class ExposedDevice extends Equatable {
  const ExposedDevice({required this.hostId, required this.hostname, required this.exploitedCveCount});

  final String hostId;
  final String hostname;
  final int exploitedCveCount;

  @override
  List<Object?> get props => [hostId, hostname, exploitedCveCount];
}

/// The answer to "most exposed devices". Mirrors `MostExposedDevicesDto`. [totalDevices] is how many devices have an
/// exploited CVE open, which can be more than [devices] holds: the server cuts the list to what was asked for.
class MostExposedDevices extends Equatable {
  const MostExposedDevices({required this.devices, required this.totalDevices, required this.validUntilUtc});

  final List<ExposedDevice> devices;
  final int totalDevices;
  final DateTime validUntilUtc;

  @override
  List<Object?> get props => [devices, totalDevices, validUntilUtc];
}

/// The KEV backlog over time. Mirrors `KevBacklogDto`. [series] holds the recorded days before today and is empty on
/// the day recording starts: nothing before it is invented. [today] is worked out live.
class KevBacklog extends Equatable {
  const KevBacklog({
    required this.series,
    required this.today,
    required this.target,
    this.syncedAtUtc,
    this.validUntilUtc,
    this.topDevices,
    this.coverage,
  });

  final List<KevBacklogPoint> series;
  final KevBacklogPoint? today;
  final List<ExposedDevice>? topDevices;
  final DateTime? syncedAtUtc;
  final DateTime? validUntilUtc;
  final String target;
  final KevCoverage? coverage;

  /// The live reading may carry coverage at either level during a rollout.
  /// A partial reading always takes precedence over a complete one.
  KevCoverage? get currentCoverage {
    final live = today?.coverage;
    if (live == null || coverage?.partial == true) return coverage;
    if (coverage == null || live.partial) return live;
    return coverage == live ? live : null;
  }

  /// All recorded days, oldest first, today last.
  List<KevBacklogPoint> get points => [...series, ?today];

  /// Only compare like assessments. The chart leaves a gap between
  /// non-consecutive dates and the daily change requires yesterday's point.
  List<KevBacklogPoint> get trendPoints {
    final current = currentCoverage;
    final live = today;
    if (live == null || current == null || current.partial) return const [];
    return [
      for (final point in series)
        if (point.coverage?.partial == false && point.coverage?.assessmentVersion == current.assessmentVersion) point,
      live,
    ];
  }

  @override
  List<Object?> get props => [series, today, target, syncedAtUtc, validUntilUtc, topDevices, coverage];
}

/// A count under a label, for the exposure report's age and severity bands. Mirrors `ExposureBandDto`.
class ExposureBand extends Equatable {
  const ExposureBand({required this.label, required this.count});

  final String label;
  final int count;

  @override
  List<Object?> get props => [label, count];
}

/// One exploited CVE still open on a device. Mirrors `ExposureReportRowDto`.
class ExposureRow extends Equatable {
  const ExposureRow({
    required this.cveId,
    required this.cvssScore,
    required this.severity,
    required this.listedUtc,
    required this.dueUtc,
    required this.devices,
    required this.firstSeenUtc,
    this.owner,
    this.targetDate,
    this.interimControl,
  });

  final String cveId;
  final double? cvssScore;
  final String severity;
  final DateTime? listedUtc;
  final DateTime? dueUtc;
  final int devices;
  final DateTime? firstSeenUtc;

  /// Who is accountable, the day it should be fixed by and what protects devices until then. Null when not set.
  final String? owner;
  final DateTime? targetDate;
  final String? interimControl;

  @override
  List<Object?> get props => [cveId, cvssScore, severity, listedUtc, dueUtc, devices, firstSeenUtc, owner, targetDate, interimControl];
}

/// The outstanding exploited CVEs, how old they are and an estimate of when they reach zero. Mirrors `ExposureReportDto`.
/// [zeroByUtc] is an estimate, and null when the trend gives no honest date: [zeroByNote] says which.
class ExposureReport extends Equatable {
  const ExposureReport({
    required this.asOfUtc,
    required this.devicesOpen,
    required this.devicesPastTarget,
    required this.cvesOpen,
    required this.deviceCvePairs,
    required this.oldestListedUtc,
    required this.newestListedUtc,
    required this.oldestFirstSeenUtc,
    required this.newestFirstSeenUtc,
    required this.ageBands,
    required this.severityBands,
    this.cvesWithoutOwner = 0,
    this.cvesPastTarget = 0,
    required this.zeroByUtc,
    required this.zeroByNote,
    required this.rows,
    this.coverage,
  });

  final DateTime asOfUtc;
  final int devicesOpen;
  final int devicesPastTarget;
  final int cvesOpen;
  final int deviceCvePairs;
  final DateTime? oldestListedUtc;
  final DateTime? newestListedUtc;
  final DateTime? oldestFirstSeenUtc;
  final DateTime? newestFirstSeenUtc;
  final List<ExposureBand> ageBands;
  final List<ExposureBand> severityBands;
  final int cvesWithoutOwner;
  final int cvesPastTarget;
  final DateTime? zeroByUtc;
  final String zeroByNote;
  final List<ExposureRow> rows;
  final KevCoverage? coverage;

  @override
  List<Object?> get props => [asOfUtc, devicesOpen, devicesPastTarget, cvesOpen, deviceCvePairs, oldestListedUtc, newestListedUtc,
        oldestFirstSeenUtc, newestFirstSeenUtc, ageBands, severityBands, cvesWithoutOwner, cvesPastTarget, zeroByUtc, zeroByNote, rows, coverage];
}

/// One operating system release in the end-of-life report. Mirrors `EndOfLifeRowDto`. [status] is `EndOfLife`, `EndsSoon`,
/// `Supported` or `Unknown`; an unknown one is never shown as supported.
class EndOfLifeRow extends Equatable {
  const EndOfLifeRow({required this.operatingSystem, required this.devices, required this.status, this.endOfLife, this.note});

  final String operatingSystem;
  final int devices;
  final String status;
  final DateTime? endOfLife;
  final String? note;

  @override
  List<Object?> get props => [operatingSystem, devices, status, endOfLife, note];
}

/// Which devices run an operating system its vendor no longer fixes. Mirrors `EndOfLifeReportDto`.
class EndOfLifeReport extends Equatable {
  const EndOfLifeReport({
    required this.asOfUtc,
    required this.sourceFetchedUtc,
    required this.devicesChecked,
    required this.devicesEndOfLife,
    required this.devicesEndingSoon,
    required this.devicesUnknown,
    required this.rows,
    required this.sourceNote,
  });

  final DateTime asOfUtc;
  final DateTime? sourceFetchedUtc;
  final int devicesChecked;
  final int devicesEndOfLife;
  final int devicesEndingSoon;
  final int devicesUnknown;
  final List<EndOfLifeRow> rows;
  final String sourceNote;

  @override
  List<Object?> get props => [asOfUtc, sourceFetchedUtc, devicesChecked, devicesEndOfLife, devicesEndingSoon, devicesUnknown, rows, sourceNote];
}

/// One Windows PC that does not have the newest monthly update. Mirrors `WindowsUpdateDeviceDto`.
/// [state] is one of `due-soon`, `behind`, `restart-pending`, `old-build` or `cannot-tell`; [daysBehind] is null unless
/// an update is out that the PC does not run.
class WindowsUpdateDevice extends Equatable {
  const WindowsUpdateDevice({
    required this.hostId,
    required this.hostname,
    required this.online,
    required this.state,
    required this.reason,
    required this.daysBehind,
    required this.nextStep,
  });

  final String hostId;
  final String hostname;
  final bool online;
  final String state;
  final String reason;
  final int? daysBehind;

  /// What an administrator can do about it, in the server's words.
  final String nextStep;

  @override
  List<Object?> get props => [hostId, hostname, online, state, reason, daysBehind, nextStep];
}

/// Where the Windows PCs stand against the newest monthly update. Mirrors `WindowsUpdateStatusDto`: the counts are for
/// PCs that are online now, [offlineBehind] says how many that are not are behind too.
class WindowsUpdateStatus extends Equatable {
  const WindowsUpdateStatus({
    required this.latestReleaseUtc,
    required this.daysSinceRelease,
    required this.onlinePcs,
    required this.current,
    required this.updateFailed,
    required this.updatedLast24Hours,
    required this.dueSoon,
    required this.behind,
    required this.restartPending,
    required this.oldBuild,
    required this.cannotTell,
    required this.offlineBehind,
    required this.graceDays,
    required this.devicesTotal,
    required this.devices,
  });

  final DateTime? latestReleaseUtc;
  final int daysSinceRelease;
  final int onlinePcs;
  final int current;
  final int updateFailed;

  /// PCs, online or not, that installed an operating system update in the last 24 hours.
  final int updatedLast24Hours;
  final int dueSoon;
  final int behind;
  final int restartPending;
  final int oldBuild;
  final int cannotTell;
  final int offlineBehind;
  final int graceDays;
  final int devicesTotal;
  final List<WindowsUpdateDevice> devices;

  @override
  List<Object?> get props => [
        latestReleaseUtc, daysSinceRelease, onlinePcs, current, updateFailed, updatedLast24Hours, dueSoon, behind, restartPending, oldBuild, cannotTell,
        offlineBehind, graceDays, devicesTotal, devices,
      ];
}

/// One Mac or Linux machine that is not current on operating system updates. Mirrors `SystemUpdateDeviceDto`.
/// [state] is one of `due-soon`, `behind`, `restart-pending`, `update-failed` or `cannot-tell`; [daysBehind] is null unless
/// an update is waiting.
class SystemUpdateDevice extends Equatable {
  const SystemUpdateDevice({
    required this.hostId,
    required this.hostname,
    required this.online,
    required this.state,
    required this.reason,
    required this.daysBehind,
    required this.nextStep,
  });

  final String hostId;
  final String hostname;
  final bool online;
  final String state;
  final String reason;
  final int? daysBehind;
  final String nextStep;

  @override
  List<Object?> get props => [hostId, hostname, online, state, reason, daysBehind, nextStep];
}

/// Where the Macs, or the Linux machines, stand on operating system updates. Mirrors `SystemUpdateStatusDto`: the counts are
/// for devices that are online now, [offlineBehind] says how many that are not are behind too. [system] is `macOS` or `Linux`.
class SystemUpdateStatus extends Equatable {
  const SystemUpdateStatus({
    required this.system,
    required this.onlineDevices,
    required this.current,
    required this.updateFailed,
    required this.updatedLast24Hours,
    required this.dueSoon,
    required this.behind,
    required this.restartPending,
    required this.cannotTell,
    required this.offlineBehind,
    required this.graceHours,
    required this.devicesTotal,
    required this.devices,
  });

  final String system;
  final int onlineDevices;
  final int current;
  final int updateFailed;

  /// Devices of this system, online or not, that installed an operating system update in the last 24 hours.
  final int updatedLast24Hours;
  final int dueSoon;
  final int behind;
  final int restartPending;
  final int cannotTell;
  final int offlineBehind;
  final int graceHours;
  final int devicesTotal;
  final List<SystemUpdateDevice> devices;

  /// Nothing to show: no device of this system is online and none is waiting on an update.
  bool get isEmpty => onlineDevices == 0 && devicesTotal == 0;

  @override
  List<Object?> get props => [
        system, onlineDevices, current, updateFailed, updatedLast24Hours, dueSoon, behind, restartPending, cannotTell,
        offlineBehind, graceHours, devicesTotal, devices,
      ];
}
