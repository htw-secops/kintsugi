import 'package:flutter/material.dart';

/// A shade of [c]: positive [by] lightens, negative darkens.
Color shade(Color c, double by) {
  final hsl = HSLColor.fromColor(c);
  return hsl.withLightness((hsl.lightness + by).clamp(0.0, 1.0)).toColor();
}

/// One upright box with depth, for the few bars that carry a trend (the months). [segments] run bottom to top as
/// (height, colour) and make one box: a gradient front, a darker right side and a lighter top. The painted height is the
/// sum plus [depth], and a box with nothing in it paints nothing.
class Bar3D extends StatelessWidget {
  const Bar3D({super.key, required this.width, required this.segments, this.depth = 7});

  final double width;
  final double depth;
  final List<(double, Color)> segments;

  static double heightOf(List<(double, Color)> segments, double depth) {
    final sum = segments.fold<double>(0, (a, s) => a + s.$1);
    return sum == 0 ? 0 : sum + depth;
  }

  @override
  Widget build(BuildContext context) => CustomPaint(size: Size(width, heightOf(segments, depth)), painter: _Bar3DPainter(segments, depth));
}

class _Bar3DPainter extends CustomPainter {
  _Bar3DPainter(this.segments, this.d);

  final List<(double, Color)> segments;
  final double d;

  @override
  void paint(Canvas canvas, Size size) {
    if (size.height == 0) return;
    final w = size.width, fw = w - d;
    var y0 = size.height;
    Color? topColour;
    for (final (h, c) in segments) {
      if (h <= 0) continue;
      final y1 = y0 - h;
      final front = Rect.fromLTRB(0, y1, fw, y0);
      canvas.drawRect(
        front,
        Paint()..shader = LinearGradient(colors: [shade(c, 0.10), shade(c, -0.10)]).createShader(front),
      );
      canvas.drawPath(
        Path()
          ..moveTo(fw, y1)
          ..lineTo(w, y1 - d)
          ..lineTo(w, y0 - d)
          ..lineTo(fw, y0)
          ..close(),
        Paint()..color = shade(c, -0.22),
      );
      topColour = c;
      y0 = y1;
    }
    if (topColour == null) return;
    canvas.drawPath(
      Path()
        ..moveTo(0, d)
        ..lineTo(d, 0)
        ..lineTo(w, 0)
        ..lineTo(fw, d)
        ..close(),
      Paint()..color = shade(topColour, 0.18),
    );
  }

  @override
  bool shouldRepaint(_Bar3DPainter old) => old.d != d || old.segments.length != segments.length || !_same(old.segments);

  bool _same(List<(double, Color)> other) {
    for (var i = 0; i < segments.length; i++) {
      if (segments[i] != other[i]) return false;
    }
    return true;
  }
}
