import 'bar_3d.dart';
import 'dart:math' as math;

import 'package:flutter/material.dart';

import 'autonomy_kev.dart' show kevAxis;
import 'autonomy_report.dart';

/// The report as it will read, drawn like a page of paper. The same [ReportDocument] is written to the
/// PDF, so what is checked here is what is downloaded.
class ReportPreview extends StatelessWidget {
  const ReportPreview({super.key, required this.document});

  final ReportDocument document;

  static const ink = Color(0xFF14202B);
  static const muted = Color(0xFF5D7280);
  static const accent = Color(0xFF0B3A4A);
  static const rule = Color(0xFF9FB4BF);
  static const own = Color(0xFF1F6FA8);
  static const admin = Color(0xFFB26B00);
  static const red = Color(0xFFC0183F);
  static const green = Color(0xFF2E7D3E);

  static Color statusColor(String s) => switch (s) {
        'R' => red,
        'A' => admin,
        'G' => green,
        _ => muted,
      };

  static TextStyle s({double size = 14, bool bold = false, Color color = ink}) =>
      TextStyle(fontSize: size, color: color, fontWeight: bold ? FontWeight.w700 : FontWeight.w400, height: 1.4);

  static const _empty = ReportDocument(title: '', subtitle: '', sections: []);

  /// One block on its own, for a place that is not the report page (the trends on the Autonomy page).
  static Widget blockWidget(ReportBlock b) => const ReportPreview(document: _empty)._block(b);

  @override
  Widget build(BuildContext context) => Center(
        child: Container(
          constraints: const BoxConstraints(maxWidth: 920),
          padding: const EdgeInsets.symmetric(horizontal: 44, vertical: 36),
          color: Colors.white,
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(document.title, style: s(size: 26, bold: true, color: accent)),
              Text(document.subtitle, style: s(size: 13, color: muted)),
              for (final section in document.sections) ...[
                const SizedBox(height: 20),
                Text(section.title, style: s(size: 17, bold: true, color: accent)),
                const Divider(color: accent, thickness: 2, height: 8),
                for (final b in section.blocks) _block(b),
              ],
            ],
          ),
        ),
      );

  Widget _block(ReportBlock b) => switch (b) {
        ReportText() => Padding(
            padding: EdgeInsets.only(top: 4, left: b.indent),
            child: Text(b.text, style: s(color: b.muted ? muted : ink, bold: b.bold, size: b.muted ? 12.5 : 14)),
          ),
        ReportBullets() => Padding(
            padding: const EdgeInsets.only(top: 4, left: 12),
            child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [for (final i in b.items) Text('•  $i', style: s())]),
          ),
        ReportStats() => Padding(
            padding: const EdgeInsets.only(top: 8),
            child: Wrap(spacing: 8, runSpacing: 8, children: [
              for (final (value, label) in b.items)
                Container(
                  width: 190,
                  padding: const EdgeInsets.all(10),
                  decoration: BoxDecoration(border: Border.all(color: rule.withValues(alpha: 0.6))),
                  child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
                    Text(value, style: s(size: 22, bold: true, color: accent)),
                    Text(label, style: s(size: 12, color: muted)),
                  ]),
                ),
            ]),
          ),
        ReportTable() => _table(b),
        ReportColumns() => _columns(b),
        ReportBars() => _bars(b),
        ReportLine() => _line(b),
        ReportArea() => _area(b),
      };

  Widget _table(ReportTable b) {
    final size = b.headers.length >= 8 ? 11.0 : 12.5;
    return Padding(
      padding: const EdgeInsets.only(top: 6),
      child: Table(
        columnWidths: b.weights == null ? null : {for (var i = 0; i < b.weights!.length; i++) i: FlexColumnWidth(b.weights![i])},
        border: TableBorder(horizontalInside: BorderSide(color: rule.withValues(alpha: 0.5)), bottom: BorderSide(color: rule.withValues(alpha: 0.5))),
        children: [
          TableRow(children: [for (final h in b.headers) Padding(padding: const EdgeInsets.all(4), child: Text(h.toUpperCase(), style: s(size: size - 1.5, bold: true, color: muted)))]),
          for (var r = 0; r < b.rows.length; r++)
            TableRow(children: [
              for (var c = 0; c < b.rows[r].length; c++)
                Padding(
                  padding: const EdgeInsets.all(4),
                  child: Text(
                    b.rows[r][c],
                    style: b.statuses[c] != null ? s(size: size, bold: true, color: statusColor(b.statuses[c]![r])) : s(size: size),
                  ),
                ),
            ]),
        ],
      ),
    );
  }

  Widget _legend(ReportColumns b) => Wrap(crossAxisAlignment: WrapCrossAlignment.center, spacing: 6, children: [
        Container(width: 9, height: 9, color: own),
        Text(b.ownLabel, style: s(size: 11, color: muted)),
        Container(width: 9, height: 9, color: admin),
        Text(b.adminLabel, style: s(size: 11, color: muted)),
      ]);

  Widget _columns(ReportColumns b) {
    const area = 150.0, head = 20.0, foot = 18.0, axis = 30.0;
    final maxTotal = b.bars.fold<int>(0, (m, x) => math.max(m, x.$2 + x.$3));
    // The scale tops out at the tallest bar; with nothing to draw it is 4, so the grid still reads.
    final top = maxTotal == 0 ? 4 : maxTotal;
    final every = b.bars.length <= 14 ? 1 : (b.bars.length / 8).ceil();

    return Padding(
      padding: const EdgeInsets.only(top: 10),
      child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
        Wrap(spacing: 12, children: [Text(b.title, style: s(size: 13, bold: true)), _legend(b)]),
        const SizedBox(height: 6),
        // At most 80 per slot, so a few months stay clear bars instead of slabs.
        Align(
          alignment: Alignment.centerLeft,
          child: ConstrainedBox(
            constraints: BoxConstraints(maxWidth: axis + b.bars.length * 80.0),
            child: SizedBox(
              height: head + area + foot,
              child: Stack(children: [
                for (final f in const [0.0, 0.5, 1.0])
                  Positioned(
                    left: 0,
                    right: 0,
                    top: head + area * (1 - f) - 6,
                    child: Row(children: [
                      SizedBox(width: axis - 6, child: Text(f == 0 ? '0' : '${(top * f).round()}', textAlign: TextAlign.right, style: s(size: 9, color: muted))),
                      const SizedBox(width: 6),
                      Expanded(child: Container(height: 1, margin: const EdgeInsets.only(top: 6), color: rule.withValues(alpha: f == 0 ? 0.9 : 0.4))),
                    ]),
                  ),
                if (maxTotal == 0)
                  Positioned(left: axis, right: 0, top: head, height: area, child: Center(child: Text('No patches in this period', style: s(size: 11, color: muted)))),
                Positioned.fill(
                  left: axis,
                  child: Row(crossAxisAlignment: CrossAxisAlignment.stretch, children: [
                    for (var i = 0; i < b.bars.length; i++)
                      Expanded(
                        child: Tooltip(
                          message: '${b.bars[i].$1}: ${b.bars[i].$2 + b.bars[i].$3} (${b.bars[i].$2} ${b.ownLabel}, ${b.bars[i].$3} ${b.adminLabel})',
                          child: LayoutBuilder(builder: (context, c) {
                            final w = (c.maxWidth - 14).clamp(2.0, 36.0);
                            final o = b.bars[i].$2, a = b.bars[i].$3;
                            final plot = b.bars.length <= 14 ? area - 6 : area;
                            return Column(children: [
                              const SizedBox(height: head),
                              SizedBox(
                                height: area,
                                child: Stack(alignment: Alignment.bottomCenter, children: [
                                  Container(
                                    width: w,
                                    decoration: BoxDecoration(color: rule.withValues(alpha: 0.15), borderRadius: const BorderRadius.vertical(top: Radius.circular(4))),
                                  ),
                                  OverflowBox(
                                    maxHeight: area + head,
                                    alignment: Alignment.bottomCenter,
                                    child: Column(mainAxisAlignment: MainAxisAlignment.end, mainAxisSize: MainAxisSize.min, children: [
                                      if (b.bars.length <= 14 && o + a > 0) Padding(padding: const EdgeInsets.only(bottom: 2), child: Text('${o + a}', style: s(size: 10, bold: true))),
                                      if (b.bars.length <= 14)
                                        Bar3D(width: w + 5, depth: 6, segments: [if (o > 0) (o / top * plot, own), if (a > 0) (a / top * plot, admin)])
                                      else ...[
                                        if (a > 0)
                                          Container(width: w, height: a / top * area, decoration: const BoxDecoration(color: admin, borderRadius: BorderRadius.vertical(top: Radius.circular(4)))),
                                        if (o > 0)
                                          Container(
                                            width: w,
                                            height: o / top * area,
                                            decoration: BoxDecoration(color: own, borderRadius: BorderRadius.vertical(top: Radius.circular(a > 0 ? 0 : 4))),
                                          ),
                                      ],
                                    ]),
                                  ),
                                ]),
                              ),
                              const SizedBox(height: 4),
                              Text(i % every == 0 ? b.bars[i].$1 : '', maxLines: 1, overflow: TextOverflow.clip, style: s(size: 10, color: muted)),
                            ]);
                          }),
                        ),
                      ),
                  ]),
                ),
              ]),
            ),
          ),
        ),
      ]),
    );
  }

  Widget _bars(ReportBars b) {
    final maxValue = b.items.fold<double>(1, (m, x) => math.max(m, x.$2));
    return Padding(
      padding: const EdgeInsets.only(top: 10),
      child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
        Text(b.title, style: s(size: 13, bold: true)),
        const SizedBox(height: 4),
        for (final item in b.items)
          Padding(
            padding: const EdgeInsets.symmetric(vertical: 2),
            child: Row(children: [
              SizedBox(width: 230, child: Text(item.$1, textAlign: TextAlign.right, style: s(size: 12))),
              const SizedBox(width: 8),
              Expanded(
                child: Align(
                  alignment: Alignment.centerLeft,
                  child: FractionallySizedBox(
                    widthFactor: math.max(0.01, item.$2 / maxValue) * 0.85,
                    child: Container(height: 12, color: own),
                  ),
                ),
              ),
              Text('${item.$2}${b.unit}', style: s(size: 12, bold: true)),
            ]),
          ),
      ]),
    );
  }

  Widget _area(ReportArea b) => Padding(
        padding: const EdgeInsets.only(top: 10),
        child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
          Wrap(spacing: 12, crossAxisAlignment: WrapCrossAlignment.center, children: [
            Text(b.title, style: s(size: 13, bold: true)),
            Container(width: 9, height: 9, color: red),
            Text(b.lowerLabel, style: s(size: 11, color: muted)),
            Container(width: 9, height: 9, color: admin),
            Text(b.upperLabel, style: s(size: 11, color: muted)),
          ]),
          SizedBox(height: 130, child: CustomPaint(size: Size.infinite, painter: _AreaPainter(b))),
        ]),
      );

  Widget _line(ReportLine b) => Padding(
        padding: const EdgeInsets.only(top: 10),
        child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
          Wrap(spacing: 10, children: [
            Text(b.title, style: s(size: 13, bold: true)),
            if (b.target != null) Text('- - ${b.targetLabel}', style: s(size: 11, color: green)),
          ]),
          SizedBox(height: 130, child: CustomPaint(size: Size.infinite, painter: _LinePainter(b))),
        ]),
      );
}

/// Two stacked areas: the lower series at the bottom and the upper one on top of it.
class _AreaPainter extends CustomPainter {
  _AreaPainter(this.area);

  final ReportArea area;

  @override
  void paint(Canvas canvas, Size size) {
    const left = 36.0, bottom = 18.0, top = 8.0;
    final w = size.width - left - 8, h = size.height - bottom - top;
    final total = area.total;
    if (total.length < 2) return;
    final axis = kevAxis(total.reduce(math.max).ceil());
    final hi = axis.max;
    double x(int i) => left + w * i / (total.length - 1);
    double y(double v) => top + h - h * v / hi;

    void text(String t, Offset at, {TextAlign align = TextAlign.left}) {
      final p = TextPainter(
        text: TextSpan(text: t, style: const TextStyle(fontSize: 10, color: ReportPreview.muted)),
        textDirection: TextDirection.ltr,
      )..layout();
      p.paint(canvas, Offset(align == TextAlign.right ? at.dx - p.width : align == TextAlign.center ? at.dx - p.width / 2 : at.dx, at.dy));
    }

    final grid = Paint()..color = ReportPreview.rule.withValues(alpha: 0.4);
    for (var n = 0; n <= 3; n++) {
      final v = axis.step * n;
      canvas.drawLine(Offset(left, y(v)), Offset(left + w, y(v)), grid);
      text('${v.round()}', Offset(left - 4, y(v) - 6), align: TextAlign.right);
    }

    Path fill(List<double> values) {
      final p = Path()..moveTo(x(0), y(0));
      for (var i = 0; i < values.length; i++) {
        p.lineTo(x(i), y(values[i]));
      }
      return p
        ..lineTo(x(values.length - 1), y(0))
        ..close();
    }

    canvas.drawPath(fill(total), Paint()..color = ReportPreview.admin.withValues(alpha: 0.25));
    canvas.drawPath(fill(area.lower), Paint()..color = ReportPreview.red.withValues(alpha: 0.7));

    // The PDF chart outlines each series with a 2pt line in its own colour, so the preview does too.
    Path line(List<double> values) {
      final p = Path()..moveTo(x(0), y(values[0]));
      for (var i = 1; i < values.length; i++) {
        p.lineTo(x(i), y(values[i]));
      }
      return p;
    }

    Paint outline(Color c) => Paint()
      ..color = c
      ..style = PaintingStyle.stroke
      ..strokeWidth = 2;
    canvas.drawPath(line(total), outline(ReportPreview.admin));
    canvas.drawPath(line(area.lower), outline(ReportPreview.red));

    final last = total.length - 1;
    for (final i in [0, last ~/ 2, last]) {
      text(area.labels[i], Offset(x(i), size.height - 13), align: i == 0 ? TextAlign.left : i == last ? TextAlign.right : TextAlign.center);
    }
  }

  @override
  bool shouldRepaint(_AreaPainter old) => old.area != area;
}

class _LinePainter extends CustomPainter {
  _LinePainter(this.line);

  final ReportLine line;

  @override
  void paint(Canvas canvas, Size size) {
    const left = 36.0;
    const bottom = 18.0;
    const top = 14.0;
    const depth = 5.0; // the ribbon's 3D offset, up and to the right
    final w = size.width - left - 8 - depth;
    final h = size.height - bottom - top;
    final values = line.values;
    if (values.length < 2) return;

    final all = [...values, ?line.target];
    final lo = (all.reduce(math.min) * 0.9).floorToDouble();
    final hi = (all.reduce(math.max) * 1.1).ceilToDouble();
    double x(int i) => left + w * i / (values.length - 1);
    double y(double v) => top + h - h * (v - lo) / (hi == lo ? 1 : hi - lo);

    final grid = Paint()..color = ReportPreview.rule.withValues(alpha: 0.4);
    void text(String t, Offset at, {Color color = ReportPreview.muted, bool bold = false, TextAlign align = TextAlign.left}) {
      final p = TextPainter(
        text: TextSpan(text: t, style: TextStyle(fontSize: 10, color: color, fontWeight: bold ? FontWeight.w700 : FontWeight.w400)),
        textDirection: TextDirection.ltr,
      )..layout();
      final dx = align == TextAlign.right ? at.dx - p.width : align == TextAlign.center ? at.dx - p.width / 2 : at.dx;
      p.paint(canvas, Offset(dx, at.dy));
    }

    String fmt(double v) => '${v == v.roundToDouble() ? v.toInt() : v}${line.suffix}';
    for (final v in [lo, (lo + hi) / 2, hi]) {
      canvas.drawLine(Offset(left, y(v)), Offset(left + w, y(v)), grid);
      text(fmt(v), Offset(left - 4, y(v) - 6), align: TextAlign.right);
    }

    if (line.target != null) {
      final dash = Paint()
        ..color = ReportPreview.green
        ..strokeWidth = 1.4;
      for (var dx = left; dx < left + w; dx += 9) {
        canvas.drawLine(Offset(dx, y(line.target!)), Offset(math.min(dx + 5, left + w), y(line.target!)), dash);
      }
    }

    // 3D: the area behind the line is pushed up and to the right, and each stretch of the line is joined to it as a lit ribbon.
    final floor = y(lo);
    final back = Path()..moveTo(x(0) + depth, floor - depth);
    for (var i = 0; i < values.length; i++) {
      back.lineTo(x(i) + depth, y(values[i]) - depth);
    }
    back
      ..lineTo(x(values.length - 1) + depth, floor - depth)
      ..close();
    canvas.drawPath(back, Paint()..color = ReportPreview.own.withValues(alpha: 0.10));
    for (var i = 0; i < values.length - 1; i++) {
      canvas.drawPath(
        Path()
          ..moveTo(x(i), y(values[i]))
          ..lineTo(x(i + 1), y(values[i + 1]))
          ..lineTo(x(i + 1) + depth, y(values[i + 1]) - depth)
          ..lineTo(x(i) + depth, y(values[i]) - depth)
          ..close(),
        Paint()..color = ReportPreview.own.withValues(alpha: 0.38),
      );
    }
    final path = Path()..moveTo(x(0), y(values[0]));
    for (var i = 1; i < values.length; i++) {
      path.lineTo(x(i), y(values[i]));
    }
    final fill = Path.from(path)
      ..lineTo(x(values.length - 1), floor)
      ..lineTo(x(0), floor)
      ..close();
    canvas.drawPath(
      fill,
      Paint()
        ..shader = LinearGradient(
          begin: Alignment.topCenter,
          end: Alignment.bottomCenter,
          colors: [ReportPreview.own.withValues(alpha: 0.28), ReportPreview.own.withValues(alpha: 0.02)],
        ).createShader(Rect.fromLTWH(left, top, w, h)),
    );
    canvas.drawPath(
      path,
      Paint()
        ..color = ReportPreview.own
        ..style = PaintingStyle.stroke
        ..strokeWidth = 2,
    );

    final lastI = values.length - 1;
    canvas.drawCircle(Offset(x(lastI), y(values[lastI])), 4, Paint()..color = ReportPreview.own);
    text(fmt(values[lastI]), Offset(x(lastI) - 4, y(values[lastI]) - 18), color: ReportPreview.ink, bold: true, align: TextAlign.right);
    for (final i in [0, lastI ~/ 2, lastI]) {
      text(line.labels[i], Offset(x(i), size.height - 13), align: i == 0 ? TextAlign.left : i == lastI ? TextAlign.right : TextAlign.center);
    }
  }

  @override
  bool shouldRepaint(_LinePainter old) => old.line != line;
}

/// A single report block drawn on a white card, so a chart made for the page reads the same on the
/// dark Autonomy screen.
class ReportPreviewBlock extends StatelessWidget {
  const ReportPreviewBlock({super.key, required this.block});

  final ReportBlock block;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.only(top: 10),
        child: Container(
          color: Colors.white,
          padding: const EdgeInsets.fromLTRB(14, 4, 14, 12),
          child: ReportPreview.blockWidget(block),
        ),
      );
}
