import 'dart:async';
import 'dart:math' as math;
import 'dart:ui' as ui;

import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';
import 'package:intl/intl.dart';

import '../../core/router/app_router.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../domain/entities/autonomy.dart';
import '../vulnerabilities/kev_coverage_notice.dart';
import 'exposure_report_dialog.dart';

/// Matching minimum heights beside the calendar. Extra coverage lines can
/// grow the card and stacked cards take only the room they need.
const kevRowHeight = 390.0;

/// Patch Tuesday (the second Tuesday of the month) for every month between [from] and [to], both days included.
List<DateTime> patchTuesdays(DateTime from, DateTime to) {
  final start = DateTime.utc(from.year, from.month, from.day);
  final end = DateTime.utc(to.year, to.month, to.day);
  final days = <DateTime>[];
  for (var month = DateTime.utc(start.year, start.month); !month.isAfter(end); month = DateTime.utc(month.year, month.month + 1)) {
    final firstTuesday = 1 + (DateTime.tuesday - month.weekday) % 7;
    final day = DateTime.utc(month.year, month.month, firstTuesday + 7);
    if (!day.isBefore(start) && !day.isAfter(end)) days.add(day);
  }
  return days;
}

/// A round axis for a chart whose highest value is [highest]: three steps of 1, 2 or 5 times a power of ten.
({double max, double step}) kevAxis(int highest) {
  final raw = math.max(highest, 3) / 3;   // at least a step of 1: a count of devices has no halves
  final magnitude = math.pow(10, (math.log(raw) / math.ln10).floor()).toDouble();
  final step = [1.0, 2.0, 5.0, 10.0].map((m) => m * magnitude).firstWhere((s) => s >= raw);
  return (max: step * 3, step: step);
}

/// Which point a pointer [dx] pixels from the plot's left edge is over, for a plot [width] pixels wide. The chart
/// draws points by date, so a missed day leaves a gap: the position is turned into a date and the nearest point wins.
int kevIndexAt(double dx, double width, List<DateTime> days) {
  if (days.length <= 1 || width <= 0) return 0;
  final span = math.max(days.last.difference(days.first).inDays, 1);
  final at = (dx / width).clamp(0.0, 1.0) * span;
  var best = 0;
  for (var i = 1; i < days.length; i++) {
    if ((days[i].difference(days.first).inDays - at).abs() < (days[best].difference(days.first).inDays - at).abs()) best = i;
  }
  return best;
}

/// Fewer than half of the applications and operating systems have a confirmed CPE, so the counts are a floor.
bool kevCoverageLow(int assessed, int notAssessed) => notAssessed > assessed;

/// Devices with an exploited (CISA KEV) CVE still open, per day: the ones within the 48-hour target stacked on the
/// overdue ones, with Patch Tuesday marked, today's figures beside the chart and the CVE on the most devices under it.
/// Sits beside the CVE calendar on the navy panel, in the dark palette's colours like the rings.
///
/// It starts with one day and fills one day at a time: nothing before the first record is invented. When most of the
/// fleet has not been assessed it says so, because a low count from a barely-assessed fleet is not a clean fleet.
class KevBacklogChart extends StatefulWidget {
  const KevBacklogChart({super.key, required this.backlog, this.assessed, this.notAssessed, this.minHeight = 0});

  final KevBacklog backlog;

  /// Applications and operating systems with a confirmed CPE, and without, from the CVE screen's summary. Null when
  /// that could not be read.
  final int? assessed;
  final int? notAssessed;
  final double minHeight;

  @override
  State<KevBacklogChart> createState() => _KevBacklogChartState();
}

class _KevBacklogChartState extends State<KevBacklogChart> {
  int? _hover;
  Timer? _expiry;
  bool _expired = false;

  static const _left = 34.0, _right = 6.0;

  @override
  void initState() {
    super.initState();
    _scheduleExpiry();
  }

  @override
  void didUpdateWidget(KevBacklogChart oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.backlog != widget.backlog) {
      _hover = null;
      _scheduleExpiry();
    }
  }

  void _scheduleExpiry() {
    _expiry?.cancel();
    final remaining = widget.backlog.validUntilUtc?.difference(DateTime.now().toUtc());
    _expired = remaining != null && remaining <= Duration.zero;
    if (remaining != null && !_expired && widget.backlog.today != null) {
      // The poll might be offline or still in flight when this reading expires.
      _expiry = Timer(remaining, () => setState(() => _expired = true));
    }
  }

  @override
  void dispose() {
    _expiry?.cancel();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    const dark = KintsugiPalette.dark;
    final today = widget.backlog.today;
    final coverage = widget.backlog.currentCoverage;
    if (today == null || _expired) {
      return Container(
        key: const Key('kev-unavailable'),
        padding: const EdgeInsets.all(18),
        constraints: BoxConstraints(minHeight: widget.minHeight),
        decoration: BoxDecoration(color: palette.nav, borderRadius: BorderRadius.circular(12)),
        child: KevCoverageNotice(coverage: _expired ? null : coverage, onNavy: true, available: false),
      );
    }
    final points = widget.backlog.trendPoints;
    final lowCoverage =
        coverage == null &&
        widget.assessed != null &&
        widget.notAssessed != null &&
        kevCoverageLow(widget.assessed!, widget.notAssessed!);
    final label = TextStyle(color: palette.navMuted, fontSize: 12);
    final figures = Wrap(
      spacing: 24,
      runSpacing: 8,
      children: [
        Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            _Figure(
              value: '${today.withinTarget}',
              words: 'within target',
              colour: dark.amber,
              key: const Key('kev-within'),
            ),
            if (today.dueWithin24Hours > 0) ...[
              const SizedBox(height: 6),
              Text(
                '${today.dueWithin24Hours} due soon',
                key: const Key('kev-due'),
                style: TextStyle(color: dark.red, fontSize: 13, fontWeight: FontWeight.w700),
              ),
              Text('within 24 hours', style: label.copyWith(fontSize: 11)),
            ],
          ],
        ),
        Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            _Figure(value: '${today.overdue}', words: 'overdue', colour: dark.red, key: const Key('kev-overdue')),
            if (today.overdueNotSeen7Days > 0)
              Text(
                '${today.overdueNotSeen7Days} not seen in 7+ days',
                key: const Key('kev-not-seen'),
                style: label.copyWith(fontSize: 11),
              ),
          ],
        ),
      ],
    );

    return Semantics(
      container: true,
      child: Container(
        key: const Key('kev-backlog'),
        constraints: BoxConstraints(minHeight: widget.minHeight),
        padding: const EdgeInsets.fromLTRB(18, 14, 18, 12),
        decoration: BoxDecoration(
          color: palette.nav,
          borderRadius: BorderRadius.circular(12),
          border: Border.all(color: palette.navLine.withValues(alpha: 0.5)),
        ),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                Expanded(
                  child: Semantics(
                    header: true,
                    child: Text(
                      'KEV backlog',
                      style: TextStyle(color: palette.onNav, fontSize: 16, fontWeight: FontWeight.w700),
                    ),
                  ),
                ),
                // Keep the report next to the heading on small cards.
                TextButton(
                  key: const Key('kev-report'),
                  style: TextButton.styleFrom(
                    foregroundColor: palette.navMuted,
                    minimumSize: Size.zero,
                    padding: const EdgeInsets.symmetric(horizontal: 8),
                    tapTargetSize: MaterialTapTargetSize.shrinkWrap,
                    visualDensity: VisualDensity.compact,
                  ),
                  onPressed: () => showExposureReport(context),
                  child: const Text('Report', semanticsLabel: 'Open KEV exposure report'),
                ),
              ],
            ),
            Text(
              '${kevDetections(today.devicesOpen)} '
              '${widget.backlog.target.isEmpty ? 'Fix within 48 hours of Kintsugi detection.' : widget.backlog.target}',
              style: TextStyle(color: palette.navMuted, fontSize: 12.5),
            ),
            const SizedBox(height: 6),
            KevCoverageNotice(key: const Key('kev-coverage'), coverage: coverage, onNavy: true),
            if (lowCoverage)
              Text(
                'Only ${widget.assessed} of ${widget.assessed! + widget.notAssessed!} applications and operating systems have been assessed.',
                key: const Key('kev-coverage-titles'),
                style: TextStyle(color: dark.amber, fontSize: 12),
              ),
            const SizedBox(height: 10),
            if (points.isEmpty) ...[
              figures,
              const SizedBox(height: 8),
              Text('The trend needs complete coverage.', style: label),
            ] else ...[
              LayoutBuilder(
                builder: (context, box) {
                  final plot = _plot(points, palette);
                  if (box.maxWidth < 420) {
                    return Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [plot, const SizedBox(height: 8), figures],
                    );
                  }
                  return Row(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Expanded(child: plot),
                      const SizedBox(width: 12),
                      SizedBox(width: 140, child: figures),
                    ],
                  );
                },
              ),
              if (widget.backlog.series.isEmpty)
                Padding(
                  padding: const EdgeInsets.only(top: 4),
                  child: Text(
                    'Recording started today. The chart fills in one day at a time.',
                    key: const Key('kev-first-day'),
                    style: label,
                  ),
                )
              else if (points.length <= widget.backlog.series.length)
                Text('Only complete assessments using the same method are shown.', style: label),
            ],
            if (today.devicesOpen > 0 && today.topCveId != null)
              InkWell(
                key: const Key('kev-top-cve'),
                onTap: () => context.go(Routes.vulnerabilitiesFor(cve: today.topCveId)),
                child: Padding(
                  padding: const EdgeInsets.symmetric(vertical: 6),
                  child: Text.rich(
                    TextSpan(
                      children: [
                        TextSpan(text: 'Detected on the most devices · ', style: label),
                        TextSpan(
                          text:
                              '${today.topCveId} · ${today.topCveDevices} ${today.topCveDevices == 1 ? 'device' : 'devices'}',
                          style: TextStyle(color: palette.onNav, fontSize: 12.5, fontWeight: FontWeight.w700),
                        ),
                        TextSpan(
                          text: '  Open CVE',
                          style: TextStyle(color: palette.navMuted, fontSize: 12, decoration: TextDecoration.underline),
                        ),
                      ],
                    ),
                  ),
                ),
              ),
            if (widget.backlog.syncedAtUtc case final at?)
              Text('Assessed ${DateFormat('d MMM yyyy HH:mm').format(at.toUtc())} UTC', style: label),
          ],
        ),
      ),
    );
  }

  Widget _plot(List<KevBacklogPoint> points, KintsugiPalette palette) {
    const dark = KintsugiPalette.dark;
    final axis = kevAxis(points.map((p) => p.devicesOpen).fold(0, math.max));
    final tuesdays = patchTuesdays(points.first.dateUtc, points.last.dateUtc);
    final days = [for (final p in points) p.dateUtc];
    final date = DateFormat('d MMM yyyy');
    return Semantics(
      key: const Key('kev-trend'),
      label:
          'Devices with open KEVs detected by day, ${date.format(days.first)} to ${date.format(days.last)}. '
          'Gaps mark days without a comparable assessment.',
      child: SizedBox(
        height: 170,
        child: LayoutBuilder(
          builder: (context, box) {
            final plotWidth = box.maxWidth - _left - _right;
            return MouseRegion(
              onHover: (e) => setState(() => _hover = kevIndexAt(e.localPosition.dx - _left, plotWidth, days)),
              onExit: (_) => setState(() => _hover = null),
              child: CustomPaint(
                size: Size(box.maxWidth, 170),
                painter: _KevPainter(
                  points: points,
                  axis: axis,
                  tuesdays: tuesdays,
                  hover: _hover,
                  overdue: dark.red,
                  within: dark.amber,
                  grid: palette.navLine.withValues(alpha: 0.5),
                  ink: palette.onNav,
                  muted: palette.navMuted,
                  card: palette.nav,
                ),
              ),
            );
          },
        ),
      ),
    );
  }
}

class _Figure extends StatelessWidget {
  const _Figure({super.key, required this.value, required this.words, required this.colour});

  final String value;
  final String words;
  final Color colour;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    return MergeSemantics(
      child: Wrap(
        spacing: 6,
        crossAxisAlignment: WrapCrossAlignment.center,
        children: [
          Text(
            value,
            style: TextStyle(color: colour, fontSize: 24, fontWeight: FontWeight.w700),
          ),
          Text(words, style: TextStyle(color: palette.navMuted, fontSize: 12)),
        ],
      ),
    );
  }
}

class _KevPainter extends CustomPainter {
  _KevPainter({
    required this.points,
    required this.axis,
    required this.tuesdays,
    required this.hover,
    required this.overdue,
    required this.within,
    required this.grid,
    required this.ink,
    required this.muted,
    required this.card,
  });

  final List<KevBacklogPoint> points;
  final ({double max, double step}) axis;
  final List<DateTime> tuesdays;
  final int? hover;
  final Color overdue, within, grid, ink, muted, card;

  static const _left = 34.0, _right = 6.0, _top = 6.0, _bottom = 18.0;

  void _text(Canvas canvas, String text, Offset at, {double size = 10.5, Color? color, bool right = false, bool bold = false}) {
    final tp = TextPainter(
      text: TextSpan(text: text, style: TextStyle(color: color ?? muted, fontSize: size, fontWeight: bold ? FontWeight.w700 : FontWeight.w400)),
      textDirection: ui.TextDirection.ltr,
    )..layout();
    tp.paint(canvas, Offset(right ? at.dx - tp.width : at.dx, at.dy));
  }

  @override
  void paint(Canvas canvas, Size size) {
    final w = size.width - _left - _right, h = size.height - _top - _bottom;
    double y(num v) => _top + h * (1 - v / axis.max);
    final first = points.first.dateUtc, span = math.max(points.last.dateUtc.difference(first).inDays, 1);
    double x(KevBacklogPoint p) => points.length == 1 ? _left + w / 2 : _left + w * p.dateUtc.difference(first).inDays / span;

    final gridPaint = Paint()
      ..color = grid
      ..strokeWidth = 1;
    for (var i = 0; i <= 3; i++) {
      final v = axis.step * i;
      canvas.drawLine(Offset(_left, y(v)), Offset(size.width - _right, y(v)), gridPaint);
      _text(canvas, v.round().toString(), Offset(_left - 6, y(v) - 6), right: true);
    }

    // Gaps in native coverage stay blank, including the transition from the old clock.
    final runs = <List<KevBacklogPoint>>[];
    for (final point in points) {
      if (runs.isEmpty || point.dateUtc.difference(runs.last.last.dateUtc).inDays != 1) {
        runs.add(<KevBacklogPoint>[]);
      }
      runs.last.add(point);
    }
    for (final run in runs) {
      if (run.length == 1) {
        final p = run.first, cx = x(p), half = points.length == 1 ? 16.0 : math.min(6.0, w / span / 3);
        canvas.drawRect(Rect.fromLTRB(cx - half, y(p.overdue), cx + half, y(0)), Paint()..color = overdue);
        canvas.drawRect(Rect.fromLTRB(cx - half, y(p.devicesOpen), cx + half, y(p.overdue)), Paint()..color = within.withValues(alpha: 0.35));
      } else {
        final below = Path()..moveTo(x(run.first), y(0));
        for (final p in run) {
          below.lineTo(x(p), y(p.overdue));
        }
        below
          ..lineTo(x(run.last), y(0))
          ..close();
        final above = Path()..moveTo(x(run.first), y(run.first.overdue));
        for (final p in run) {
          above.lineTo(x(p), y(p.devicesOpen));
        }
        for (final p in run.reversed) {
          above.lineTo(x(p), y(p.overdue));
        }
        above.close();
        canvas.drawPath(above, Paint()..color = within.withValues(alpha: 0.30));
        canvas.drawPath(below, Paint()..color = overdue);
        final line = Path()..moveTo(x(run.first), y(run.first.devicesOpen));
        for (final p in run) {
          line.lineTo(x(p), y(p.devicesOpen));
        }
        canvas.drawPath(
          line,
          Paint()
            ..color = within
            ..style = PaintingStyle.stroke
            ..strokeWidth = 2
            ..strokeJoin = StrokeJoin.round,
        );
      }
    }

    // Patch Tuesday, dashed; a label only where it clears the one before.
    var lastLabel = -1000.0;
    for (final day in tuesdays) {
      final px = points.length == 1 ? _left + w / 2 : _left + w * day.difference(first).inDays / span;
      for (var yy = _top; yy < y(0); yy += 6) {
        canvas.drawLine(Offset(px, yy), Offset(px, math.min(yy + 3, y(0))), Paint()..color = muted..strokeWidth = 1);
      }
      if (px - lastLabel > 90 && px + 90 < size.width) {
        _text(canvas, 'PATCH TUESDAY', Offset(px + 3, _top), size: 9.5);
        lastLabel = px;
      }
    }

    final fmt = DateFormat('d MMM');
    _text(canvas, fmt.format(points.first.dateUtc), Offset(_left, size.height - 14));
    if (points.length > 1) _text(canvas, fmt.format(points.last.dateUtc), Offset(size.width - _right, size.height - 14), right: true);

    final i = hover;
    if (i != null && i < points.length) {
      final p = points[i], px = x(p);
      canvas.drawLine(Offset(px, _top), Offset(px, y(0)), Paint()..color = ink.withValues(alpha: 0.6)..strokeWidth = 1);
      canvas.drawCircle(Offset(px, y(p.devicesOpen)), 4, Paint()..color = within);
      final lines = [DateFormat('d MMM yyyy').format(p.dateUtc), '${p.devicesOpen} detected', '${p.withinTarget} within target', '${p.overdue} overdue'];
      const boxW = 144.0, boxH = 66.0;
      final bx = px + 8 + boxW > size.width ? math.max(0.0, px - 8 - boxW) : px + 8;
      canvas.drawRRect(RRect.fromRectAndRadius(Rect.fromLTWH(bx, _top + 4, boxW, boxH), const Radius.circular(6)), Paint()..color = card);
      canvas.drawRRect(
        RRect.fromRectAndRadius(Rect.fromLTWH(bx, _top + 4, boxW, boxH), const Radius.circular(6)),
        Paint()..color = grid..style = PaintingStyle.stroke,
      );
      for (var n = 0; n < lines.length; n++) {
        _text(canvas, lines[n], Offset(bx + 8, _top + 9 + n * 14), color: n == 0 ? ink : muted, bold: n == 0, size: 11);
      }
    }
  }

  @override
  bool shouldRepaint(_KevPainter old) => old.points != points || old.hover != hover || old.axis != axis || old.overdue != overdue;
}
