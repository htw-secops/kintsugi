import 'package:equatable/equatable.dart';

import '../../domain/entities/enums.dart';
import '../../domain/entities/host.dart';
import '../../domain/entities/patch_failure.dart';

/// What kind of trouble a host is in, which is what the Patch Health tabs split on.
enum HealthKind {
  /// The operating system's own update ran and failed.
  osUpdate,

  /// An application's upgrade script ran and failed.
  application,

  /// Updates are pending and the host has not been seen, so nothing can be tried.
  offline,
}

/// One thing wrong with one host, with the reason in words.
///
/// Built from what the server already knows — the outstanding Failed Updates rows and the Hosts
/// list — so this screen invents no data of its own. In particular there is no "user connected"
/// here: the agents do not tell the server that yet, and a column that guessed would be worse than
/// no column.
class HealthItem extends Equatable {
  const HealthItem({
    required this.key,
    required this.kind,
    required this.hostId,
    required this.hostname,
    required this.operatingSystem,
    required this.subject,
    required this.cause,
    required this.explanation,
    required this.suggestedFix,
    required this.tries,
    required this.since,
    required this.details,
    this.osUpdatePending = false,
  });

  /// Unique per row, for keying the expanded panel.
  final String key;
  final HealthKind kind;
  final String hostId;
  final String hostname;
  final String? operatingSystem;

  /// What is failing: "Windows Update", an application's name, or "Pending updates".
  final String subject;

  /// Why, in a few words.
  final String cause;
  final String explanation;
  final String suggestedFix;

  /// Failed attempts, or 0 for an offline host that nothing has been tried on.
  final int tries;

  /// When this started, on the host's own clock: the first failure, or the last time it was seen.
  final DateTime? since;

  /// The installer's captured output, or null when there is none to show.
  final String? details;

  /// Whether the host has an operating system update waiting, which is what "Patch now" installs.
  /// Known for an operating system failure (that is what failed) and for an offline host from the
  /// Hosts list; never for an application failure.
  final bool osUpdatePending;

  /// Whether the Patch now button can act on this row.
  ///
  /// Windows and Linux hosts (IP-1339): those agents install the operating-system update on a forced run
  /// named for the system. The macOS agent is deliberately not offered it here, and an instruction an agent
  /// cannot act on would be dropped without a word. And only a row about the operating system: an application
  /// failure is repaired from Failed Updates, where the script is.
  bool get canPatchNow =>
      patchNowNameFor(operatingSystem) != null &&
      (kind == HealthKind.osUpdate || (kind == HealthKind.offline && osUpdatePending));

  @override
  List<Object?> get props => [
        key,
        kind,
        hostId,
        hostname,
        operatingSystem,
        subject,
        cause,
        explanation,
        suggestedFix,
        tries,
        since,
        details,
        osUpdatePending,
      ];
}

/// The application name an operating system patch-now travels under. The Windows agent files a failed
/// update under the same name and takes a forced run for it as "install the Windows update now and
/// restart"; see `OS_FAILURE_APPLICATION_NAME` in its `os_update.rs`.
const windowsPatchNowName = 'Windows';
const windowsPatchNowPlatform = 'Windows';

/// The same for a Linux host (`OS_FAILURE_APPLICATION_NAME` in the Linux agent's `os_update.rs`): its forced run
/// installs the waiting package updates, new kernels included, and never restarts a desktop.
const linuxPatchNowName = 'Linux';

/// The name Patch now sends for a host's operating system, worked out from its operating-system text the way
/// `hostSystem` does: `Windows`, `Linux`, or null for macOS and for a host whose system is not known (nothing is
/// sent that no agent would act on).
String? patchNowNameFor(String? operatingSystem) {
  final os = (operatingSystem ?? '').toLowerCase();
  if (os.isEmpty) return null;
  if (os.contains('windows')) return windowsPatchNowName;
  if (os.contains('mac') || os.contains('darwin')) return null;
  return linuxPatchNowName;
}

/// Turns the outstanding failures and the host list into the rows Patch Health shows, worst first:
/// operating system failures, then application failures, then offline hosts; within each, the
/// most-repeated and the longest-running first.
///
/// An offline host is listed only when it has updates waiting, and not when it is already listed for
/// an operating system failure — it would be one problem shown twice.
///
/// **End-user devices only** (IP-1129): a server, and every failure on one, is left out, as it is of every other
/// fleet figure (the server's `FleetFigures`). A server is patched on its own terms, so it is not the end-user
/// patch cycle's failure. Call [endUserDevices] on the host list for the fleet size beside these rows.
List<HealthItem> buildHealthItems({
  required List<PatchFailure> failures,
  required List<HostSummary> hosts,
}) {
  final serverIds = {for (final host in hosts) if (host.role == HostRole.server) host.id};
  hosts = endUserDevices(hosts);
  final hostsById = {for (final host in hosts) host.id: host};
  final items = <HealthItem>[];
  final hostsWithOsFailure = <String>{};

  for (final failure in failures.where((f) => f.isOutstanding)) {
    if (serverIds.contains(failure.hostId)) continue;
    final host = hostsById[failure.hostId];
    final isOs = failure.isOperatingSystemUpdate;
    if (isOs) hostsWithOsFailure.add(failure.hostId);

    items.add(HealthItem(
      key: 'failure-${failure.id}',
      kind: isOs ? HealthKind.osUpdate : HealthKind.application,
      hostId: failure.hostId,
      hostname: failure.hostname,
      operatingSystem: host?.operatingSystem,
      subject: failure.title,
      cause: failure.causeTitle ?? 'The upgrade script failed',
      explanation: failure.causeExplanation ??
          'The upgrade for ${failure.applicationName} ran on this host and failed.',
      suggestedFix: failure.suggestedFix ??
          'Open it in Failed Updates to read the output and repair the script.',
      tries: failure.failureCount,
      since: failure.firstFailedUtc,
      details: failure.details,
      osUpdatePending: isOs,
    ));
  }

  for (final host in hosts) {
    if (host.status != HostStatus.offline) continue;
    if (hostsWithOsFailure.contains(host.id)) continue;
    final waiting = host.operatingSystemUpdateAvailable == true || host.appUpdatesAvailableCount > 0;
    if (!waiting) continue;

    items.add(HealthItem(
      key: 'offline-${host.id}',
      kind: HealthKind.offline,
      hostId: host.id,
      hostname: host.hostname,
      operatingSystem: host.operatingSystem,
      subject: 'Pending updates',
      cause: 'Offline or asleep',
      explanation: 'The host has updates waiting and has not checked in, so nothing can be tried on it.',
      suggestedFix: 'Nothing to do: it patches when it comes back online. If it should be on, check the machine.',
      tries: 0,
      since: host.lastSeenUtc,
      details: null,
      osUpdatePending: host.operatingSystemUpdateAvailable == true,
    ));
  }

  items.sort((a, b) {
    final byKind = a.kind.index.compareTo(b.kind.index);
    if (byKind != 0) return byKind;
    final byTries = b.tries.compareTo(a.tries);
    if (byTries != 0) return byTries;
    final aSince = a.since;
    final bSince = b.since;
    if (aSince == null || bSince == null) return 0;
    return aSince.compareTo(bSince);
  });

  return items;
}

/// [hosts] without the servers, and without IT stock waiting for a wipe or disposal: what Patch Health counts as the fleet
/// (IP-1129, IP-1343).
List<HostSummary> endUserDevices(List<HostSummary> hosts) =>
    [for (final host in hosts) if (host.role == HostRole.endUserDevice && !host.isRetiringStock) host];

/// Hosts with at least one row — the headline number, since a host failing twice is one machine to
/// look at.
int hostsNeedingAttention(List<HealthItem> items) => items.map((i) => i.hostId).toSet().length;

/// How many failures the server closed today as false positives (the application was already at the
/// version the failed attempt was reaching for). "Today" is the viewer's local calendar day.
int autoResolvedToday(List<PatchFailure> failures, DateTime now) => failures.where((f) {
      final resolved = f.resolvedUtc?.toLocal();
      return f.isFalsePositive &&
          resolved != null &&
          resolved.year == now.year &&
          resolved.month == now.month &&
          resolved.day == now.day;
    }).length;

/// How urgent a group of hosts failing for the same reason is.
enum ProblemPriority { critical, high, medium }

/// A share of the fleet at or above this makes a problem critical.
const criticalFleetShare = 0.10;

/// A share at or above this makes it high.
const highFleetShare = 0.03;

/// This many hosts newly failing in the last 24 hours makes a problem critical (high from a quarter
/// of it): a small group that is growing fast is the one to look at before a big, old one.
const criticalNewIn24Hours = 20;

/// Every host failing for the same reason, which is what the "By problem" tab ranks.
class ProblemGroup extends Equatable {
  const ProblemGroup({
    required this.key,
    required this.kind,
    required this.subject,
    required this.cause,
    required this.suggestedFix,
    required this.items,
    required this.hostCount,
    required this.newIn24Hours,
    required this.oldestSince,
    required this.priority,
  });

  final String key;
  final HealthKind kind;
  final String subject;
  final String cause;
  final String suggestedFix;

  /// One row per host, most-repeated first.
  final List<HealthItem> items;

  /// Distinct hosts: a host failing twice for the same reason counts once.
  final int hostCount;

  /// Hosts whose first failure was in the last 24 hours.
  final int newIn24Hours;
  final DateTime? oldestSince;
  final ProblemPriority priority;

  @override
  List<Object?> get props => [key, kind, subject, cause, suggestedFix, items, hostCount, newIn24Hours, oldestSince, priority];
}

ProblemPriority problemPriority({required int hostCount, required int fleetSize, required int newIn24Hours}) {
  final share = fleetSize == 0 ? 0.0 : hostCount / fleetSize;
  if (share >= criticalFleetShare || newIn24Hours >= criticalNewIn24Hours) return ProblemPriority.critical;
  if (share >= highFleetShare || newIn24Hours >= criticalNewIn24Hours ~/ 4) return ProblemPriority.high;
  return ProblemPriority.medium;
}

/// Groups failing hosts by what is wrong — the same kind, subject and cause — and ranks the groups:
/// priority first, then the most hosts, then the oldest. An offline host is not a failure, so it is
/// left out. [fleetSize] is every end-user device Kintsugi knows (servers are not the fleet here, IP-1129), which is
/// what "a share of the fleet" means.
List<ProblemGroup> buildProblemGroups(List<HealthItem> items, {required int fleetSize, required DateTime now}) {
  final byKey = <String, List<HealthItem>>{};
  for (final item in items.where((i) => i.kind != HealthKind.offline)) {
    byKey.putIfAbsent('${item.kind.name}|${item.subject}|${item.cause}', () => []).add(item);
  }

  final groups = <ProblemGroup>[
    for (final MapEntry(:key, value: rows) in byKey.entries)
      () {
        final hostCount = rows.map((r) => r.hostId).toSet().length;
        final since = [for (final r in rows) if (r.since != null) r.since!];
        final newIn24Hours = rows
            .where((r) => r.since != null && now.difference(r.since!) < const Duration(hours: 24))
            .map((r) => r.hostId)
            .toSet()
            .length;
        return ProblemGroup(
          key: key,
          kind: rows.first.kind,
          subject: rows.first.subject,
          cause: rows.first.cause,
          suggestedFix: rows.first.suggestedFix,
          items: [...rows]..sort((a, b) => b.tries.compareTo(a.tries)),
          hostCount: hostCount,
          newIn24Hours: newIn24Hours,
          oldestSince: since.isEmpty ? null : since.reduce((a, b) => a.isBefore(b) ? a : b),
          priority: problemPriority(hostCount: hostCount, fleetSize: fleetSize, newIn24Hours: newIn24Hours),
        );
      }(),
  ];

  groups.sort((a, b) {
    final byPriority = a.priority.index.compareTo(b.priority.index);
    if (byPriority != 0) return byPriority;
    final byHosts = b.hostCount.compareTo(a.hostCount);
    if (byHosts != 0) return byHosts;
    final aSince = a.oldestSince;
    final bSince = b.oldestSince;
    if (aSince == null || bSince == null) return 0;
    return aSince.compareTo(bSince);
  });
  return groups;
}
