import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:go_router/go_router.dart';
import 'package:intl/intl.dart';

import '../../core/router/app_router.dart';
import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../domain/entities/host.dart';

/// How long ago [when] was, the way NinjaOne's Last Uptime column says it: "28 minutes ago",
/// "3 days ago", "a month ago". Null for a host that has never checked in.
///
/// [now] is a parameter only so a test can pin the clock.
String? hostRelativeAgo(DateTime? when, {DateTime? now}) {
  if (when == null) return null;
  final minutes = (now ?? DateTime.now()).toUtc().difference(when.toUtc()).inMinutes;
  if (minutes < 1) return 'just now';
  if (minutes < 60) return minutes == 1 ? 'a minute ago' : '$minutes minutes ago';
  final hours = minutes ~/ 60;
  if (hours < 24) return hours == 1 ? 'an hour ago' : '$hours hours ago';
  final days = hours ~/ 24;
  if (days < 30) return days == 1 ? 'a day ago' : '$days days ago';
  final months = days ~/ 30;
  if (months < 12) return months == 1 ? 'a month ago' : '$months months ago';
  final years = days ~/ 365;
  return years <= 1 ? 'a year ago' : '$years years ago';
}

/// The Servers view's uptime line (IP-1131): "Up 3 days", "Up 5 hours", "Up 12 minutes", from the boot time the host's
/// agent reports, or "Uptime unknown" before one has. Not "Last uptime", which is the last check-in. After a server run,
/// this is how an administrator sees whether its only-if-needed restart happened.
///
/// [now] is a parameter only so a test can pin the clock.
String serverUptimeText(DateTime? lastBootUtc, {DateTime? now}) {
  if (lastBootUtc == null) return 'Uptime unknown';
  final minutes = (now ?? DateTime.now()).toUtc().difference(lastBootUtc.toUtc()).inMinutes;
  if (minutes < 1) return 'Up less than a minute';
  if (minutes < 60) return minutes == 1 ? 'Up 1 minute' : 'Up $minutes minutes';
  final hours = minutes ~/ 60;
  if (hours < 24) return hours == 1 ? 'Up 1 hour' : 'Up $hours hours';
  final days = hours ~/ 24;
  return days == 1 ? 'Up 1 day' : 'Up $days days';
}

/// The details panel's Warranty line: "Ends 2027-03-15 (HP)", "Ended 2025-01-02 (Microsoft)", or
/// "No warranty found (checked 2026-12-01)" when a lookup ran and no source had a date for the serial.
/// Null when no lookup has run, so the row is left out, as a blank Model is.
///
/// [now] is a parameter only so a test can pin the clock.
String? hostWarrantyText(HostSummary host, {DateTime? now}) {
  final day = DateFormat('yyyy-MM-dd');
  final ends = host.warrantyEndsUtc;
  if (ends == null) {
    final checked = host.warrantyCheckedUtc;
    return checked == null ? null : 'No warranty found (checked ${day.format(checked.toLocal())})';
  }
  final verb = ends.isBefore(now ?? DateTime.now()) ? 'Ended' : 'Ends';
  final source = host.warrantySource == null ? '' : ' (${host.warrantySource})';
  // A vendor's end date is a calendar day the server stores as midnight UTC; local time would show the day
  // before anywhere west of UTC.
  return '$verb ${day.format(ends.toUtc())}$source';
}

/// The status-chip key each health state is drawn with: the palette's green, amber and red.
String hostHealthChipKey(HostHealthState state) => switch (state) {
      HostHealthState.healthy => 'up-to-date',
      HostHealthState.pending => 'update-available',
      HostHealthState.problem => 'patch-failed',
    };

/// The colour of a health state, for the tiles, the legend and the bars.
Color hostHealthColor(KintsugiPalette palette, HostHealthState state) => switch (state) {
      HostHealthState.healthy => palette.green,
      HostHealthState.pending => palette.amber,
      HostHealthState.problem => palette.red,
    };

/// Puts [text] on the clipboard and says so for a moment.
///
/// Used for every copy icon on the page (hostname, serial, and the person's details once revealed),
/// so they all behave and read the same.
Future<void> copyHostValue(BuildContext context, String text) async {
  await Clipboard.setData(ClipboardData(text: text));
  if (!context.mounted) return;
  final messenger = ScaffoldMessenger.maybeOf(context);
  messenger
    ?..hideCurrentSnackBar()
    ..showSnackBar(
      SnackBar(
        content: Text('Copied $text'),
        duration: const Duration(milliseconds: 2200),
        behavior: SnackBarBehavior.floating,
        width: 360,
      ),
    );
}

/// "Unstable" on a host row: a grey badge, never a health colour. It marks a device that shut down unexpectedly or
/// logged a fatal hardware error, which may be why a patch did not finish; it does not mean a patch needs a fix.
class UnstableBadge extends StatelessWidget {
  const UnstableBadge({super.key});

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;

    return Tooltip(
      message: 'Shut down unexpectedly or had a hardware error recently. This can interrupt a patch.',
      child: Container(
        key: const Key('unstable-badge'),
        padding: const EdgeInsets.symmetric(horizontal: 7, vertical: 2),
        decoration: BoxDecoration(border: Border.all(color: palette.border)),
        child: Text('UNSTABLE', style: AppTheme.label(color: palette.muted, size: 9.5)),
      ),
    );
  }
}

/// "Maintenance" on a host row: a grey badge, like Unstable. An administrator holds patching on this host on
/// purpose, so a host that looks behind on patches is not a surprise.
class MaintenanceBadge extends StatelessWidget {
  const MaintenanceBadge({super.key});

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;

    return Tooltip(
      message: 'An administrator is holding patching on this host. It gets no patch work until maintenance ends. Operating-system updates, baselines and agent updates still run.',
      child: Container(
        key: const Key('maintenance-badge'),
        padding: const EdgeInsets.symmetric(horizontal: 7, vertical: 2),
        decoration: BoxDecoration(border: Border.all(color: palette.border)),
        child: Text('MAINTENANCE', style: AppTheme.label(color: palette.muted, size: 9.5)),
      ),
    );
  }
}

/// "2 failed patches" as a link to Failed Updates narrowed to this host, where the applications are named.
class FailedPatchesLink extends StatelessWidget {
  const FailedPatchesLink({super.key, required this.hostname, required this.text});

  final String hostname;
  final String text;

  @override
  Widget build(BuildContext context) => Tooltip(
        message: 'See which applications failed on $hostname',
        child: InkWell(
          key: const Key('failed-patches-link'),
          onTap: () => context.go(Routes.applicationsFailedOn(hostname)),
          child: Text(
            text,
            style: Theme.of(context).textTheme.bodySmall?.copyWith(decoration: TextDecoration.underline),
          ),
        ),
      );
}

/// Green only for a host whose expected agents are all running. Unknown and degraded are amber: not proven
/// bad, but not covered either. Missing and stopped are red.
String securityAgentsChipKey(String state) => switch (state) {
      'OK' => 'up-to-date',
      'MISSING' || 'STOPPED' => 'patch-failed',
      _ => 'update-available',
    };

/// The CrowdStrike column's word (IP-1320, `HostDto.CrowdStrike`) as a label. A word a later server adds reads as "Unknown",
/// never as healthy.
String crowdStrikeLabel(String word) => switch (word) {
      'contained' => 'Contained',
      'notInstalled' => 'Not installed',
      'stopped' => 'Stopped',
      'notInCrowdStrike' => 'Not in CrowdStrike',
      'notSeen' => 'Not seen 7+ days',
      'reducedFunctionality' => 'Reduced functionality',
      'degraded' => 'Degraded',
      'ok' => 'OK',
      _ => 'Unknown',
    };

/// OK is the healthy key and Unknown the unknown one; Contained, Not installed and Not in CrowdStrike are the problem (red)
/// key, and the rest amber. The keys `securityAgentsChipKey` uses.
String crowdStrikeChipKey(String word) => switch (word) {
      'ok' => 'up-to-date',
      'contained' || 'notInstalled' || 'notInCrowdStrike' => 'patch-failed',
      'stopped' || 'notSeen' || 'reducedFunctionality' || 'degraded' => 'update-available',
      _ => 'unknown',
    };

/// The Snipe-IT chip's colour (IP-1320): deployable green, pending amber, undeployable or archived red.
String snipeStatusChipKey(HostSnipe snipe) => switch (snipe.archived ? 'archived' : snipe.statusType) {
      'deployable' => 'up-to-date',
      'pending' => 'update-available',
      'undeployable' || 'archived' => 'patch-failed',
      _ => 'unknown',
    };
