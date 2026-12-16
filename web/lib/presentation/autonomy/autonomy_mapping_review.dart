import 'dart:async';
import 'dart:math' as math;

import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';

import '../../core/router/app_router.dart';
import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/vulnerability.dart';
import '../applications/widgets/app_icon.dart';

/// What the CVE mapping queue holds that a person should look at, worked out from the queue's own rows.
///
/// Two kinds, because they are two different risks:
/// - **Awaiting review**: a suggestion nobody has confirmed. Nothing is assessed for it yet, so what it would add
///   to the exploited count is not known until it is confirmed; the honest number here is how many devices it
///   covers.
/// - **Confirmed, with exploited CVEs**: a mapping already in use that puts devices on a known exploited CVE.
///   A wrong mapping of a widely installed product shows up here as a jump in the KEV backlog, so these are the
///   ones worth a second look.
///
/// Nothing is decided here: every figure is read off a row.
class MappingReview {
  const MappingReview({
    required this.awaiting,
    required this.awaitingDevices,
    required this.exploited,
    required this.exploitedDevices,
    required this.top,
  });

  /// How many logos the circle holds. More than this is still in the queue, behind the button.
  static const shown = 14;

  factory MappingReview.from(List<CpeMapping> mappings) {
    final awaiting = mappings
        .where((m) => m.status == CpeMappingStatus.suggested)
        .toList();
    final exploited = mappings
        .where(
          (m) =>
              m.status == CpeMappingStatus.confirmed &&
              m.knownExploitedCount > 0,
        )
        .toList();
    // The most devices first: the rows that touch the most devices are the ones a mistake costs most on.
    int byDevices(CpeMapping a, CpeMapping b) =>
        b.hostCount.compareTo(a.hostCount);
    // An awaiting mapping to a product CISA lists many exploited CVEs for is the one a wrong confirm costs most on.
    int byCisa(CpeMapping a, CpeMapping b) {
      final c = (b.cisaListedCount ?? 0).compareTo(a.cisaListedCount ?? 0);
      return c != 0 ? c : byDevices(a, b);
    }

    final top = [
      ...exploited..sort(byDevices),
      ...awaiting..sort(byCisa),
    ].take(shown).toList();
    return MappingReview(
      awaiting: awaiting.length,
      awaitingDevices: awaiting.fold(0, (sum, m) => sum + m.hostCount),
      exploited: exploited.length,
      exploitedDevices: exploited.fold(0, (sum, m) => sum + m.hostCount),
      top: top,
    );
  }

  final int awaiting;
  final int awaitingDevices;
  final int exploited;
  final int exploitedDevices;

  /// The rows drawn as logos, exploited ones first, each group by devices.
  final List<CpeMapping> top;

  bool get isEmpty => awaiting == 0 && exploited == 0;
  int get total => awaiting + exploited;
}

/// Where each of [count] logos sits, as a fraction of the circle's box (0..1 each way): one ring up to eight,
/// two rings above that. Pure, so a test can pin it.
List<Offset> ringPositions(int count) {
  if (count <= 0) return const [];
  final outerCount = count <= 8 ? count : (count * 0.6).ceil();
  final innerCount = count - outerCount;
  Offset at(int i, int n, double radius, double turn) {
    final angle = -math.pi / 2 + turn + 2 * math.pi * i / n;
    return Offset(
      0.5 + radius * math.cos(angle),
      0.5 + radius * math.sin(angle),
    );
  }

  return [
    for (var i = 0; i < outerCount; i++) at(i, outerCount, 0.40, 0),
    for (var i = 0; i < innerCount; i++)
      at(i, innerCount, 0.22, math.pi / innerCount),
  ];
}

String _devices(int n) => n == 1 ? '1 device' : '$n devices';

/// Red for a mapping already in use with an exploited CVE, amber for one still waiting.
Color _ring(KintsugiPalette palette, {required bool exploited}) =>
    exploited ? palette.red : palette.amber;

/// The Autonomy page's "CVE mappings to check" card: a circle of round app logos, a ring colour that says why each
/// is there, and a card on hover with what a person needs to decide. Approving works from here for an awaiting
/// mapping (the same tick as CVE Mapping's row, which the server confirms without asking NVD again); the buttons
/// below open CVE Mapping already filtered for everything else.
class MappingReviewCard extends StatelessWidget {
  const MappingReviewCard({
    super.key,
    required this.review,
    this.onApprove,
    this.onNotApplicable,
    this.error,
  });

  final MappingReview review;

  /// Called with the mapping to approve / mark not applicable. Null hides the button, so a page without a way to
  /// do it (a test, an older server) only links to CVE Mapping.
  final Future<void> Function(CpeMapping)? onApprove;
  final Future<void> Function(CpeMapping)? onNotApplicable;

  /// What the last Approve or Not applicable said when it did not work.
  final String? error;

  static const _box = 340.0;

  @override
  Widget build(BuildContext context) {
    final r = review;
    final palette = context.palette;
    return KintsugiPanel(
      key: const Key('mapping-review'),
      // Full width, like the panels around it: a panel in this page's Column takes its content's width otherwise.
      child: SizedBox(
        width: double.infinity,
        child: Padding(
          padding: const EdgeInsets.all(16),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(
                'CVE MAPPINGS TO CHECK',
                style: Theme.of(context).textTheme.titleMedium,
              ),
              const SizedBox(height: 4),
              const HintText(
                'Point at an application to see what it was matched to, and approve it or not.',
              ),
              const SizedBox(height: 8),
              if (r.isEmpty)
                const Text(
                  'Nothing to check: every mapping has been decided and none of them has an exploited CVE open.',
                )
              else ...[
                Center(
                  child: SizedBox(
                    width: _box,
                    height: _box,
                    child: Stack(
                      children: [
                        Align(
                          child: Column(
                            mainAxisSize: MainAxisSize.min,
                            children: [
                              Text(
                                '${r.total}',
                                key: const Key('mapping-review-total'),
                                style: AppTheme.label(
                                  color: palette.text,
                                  size: 40,
                                ),
                              ),
                              Text(
                                'to check',
                                style: AppTheme.label(
                                  color: palette.muted,
                                  size: 13,
                                ),
                              ),
                            ],
                          ),
                        ),
                        for (final (i, spot) in ringPositions(
                          r.top.length,
                        ).indexed)
                          Positioned(
                            left: spot.dx * _box - _MappingBubble.size / 2,
                            top: spot.dy * _box - _MappingBubble.size / 2,
                            child: _MappingBubble(
                              mapping: r.top[i],
                              below: spot.dy < 0.5,
                              onApprove: onApprove,
                              onNotApplicable: onNotApplicable,
                            ),
                          ),
                      ],
                    ),
                  ),
                ),
                Center(
                  child: Wrap(
                    spacing: 16,
                    runSpacing: 4,
                    children: [
                      _Key(
                        color: _ring(palette, exploited: true),
                        label: '${r.exploited} in use with an exploited CVE',
                      ),
                      _Key(
                        color: _ring(palette, exploited: false),
                        label: '${r.awaiting} awaiting review',
                      ),
                    ],
                  ),
                ),
                if (r.total > r.top.length)
                  Padding(
                    padding: const EdgeInsets.only(top: 4),
                    child: Center(
                      child: HintText(
                        '${r.total - r.top.length} more are in CVE Mapping.',
                      ),
                    ),
                  ),
                if (error != null)
                  Padding(
                    padding: const EdgeInsets.only(top: 8),
                    child: Text(
                      error!,
                      key: const Key('mapping-review-error'),
                      style: TextStyle(color: palette.danger),
                    ),
                  ),
                const SizedBox(height: 12),
                Wrap(
                  spacing: 8,
                  runSpacing: 8,
                  children: [
                    if (r.awaiting > 0)
                      PrimaryButton(
                        label: 'Review ${r.awaiting} in CVE Mapping',
                        onPressed: () => context.go(
                          Routes.vulnerabilitiesMappingFor(
                            status: CpeMappingStatus.suggested.name,
                          ),
                        ),
                      ),
                    if (r.exploited > 0)
                      SecondaryButton(
                        label: 'Check ${r.exploited} with exploited CVEs',
                        onPressed: () => context.go(
                          Routes.vulnerabilitiesMappingFor(
                            status: CpeMappingStatus.confirmed.name,
                            cves: 'exploited',
                          ),
                        ),
                      ),
                  ],
                ),
              ],
            ],
          ),
        ),
      ),
    );
  }
}

class _Key extends StatelessWidget {
  const _Key({required this.color, required this.label});

  final Color color;
  final String label;

  @override
  Widget build(BuildContext context) => Row(
    mainAxisSize: MainAxisSize.min,
    children: [
      Container(
        width: 10,
        height: 10,
        decoration: BoxDecoration(color: color, shape: BoxShape.circle),
      ),
      const SizedBox(width: 6),
      Text(label, style: const TextStyle(fontSize: 12.5)),
    ],
  );
}

/// One round logo. Hover (or a tap) opens the card; leaving it closes it after a moment, so the pointer can move
/// from the logo onto the card's buttons.
class _MappingBubble extends StatefulWidget {
  const _MappingBubble({
    required this.mapping,
    required this.below,
    this.onApprove,
    this.onNotApplicable,
  });

  static const size = 52.0;

  final CpeMapping mapping;

  /// The card opens below the logo (for a logo in the upper half) or above it.
  final bool below;
  final Future<void> Function(CpeMapping)? onApprove;
  final Future<void> Function(CpeMapping)? onNotApplicable;

  @override
  State<_MappingBubble> createState() => _MappingBubbleState();
}

class _MappingBubbleState extends State<_MappingBubble> {
  final _portal = OverlayPortalController();
  final _link = LayerLink();
  Timer? _closing;

  void _open() {
    _closing?.cancel();
    if (!_portal.isShowing) _portal.show();
  }

  void _closeSoon() {
    _closing?.cancel();
    _closing = Timer(const Duration(milliseconds: 250), () {
      if (mounted && _portal.isShowing) _portal.hide();
    });
  }

  @override
  void dispose() {
    _closing?.cancel();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final m = widget.mapping;
    final palette = context.palette;
    return OverlayPortal(
      controller: _portal,
      overlayChildBuilder: (_) => CompositedTransformFollower(
        link: _link,
        targetAnchor: widget.below
            ? Alignment.bottomCenter
            : Alignment.topCenter,
        followerAnchor: widget.below
            ? Alignment.topCenter
            : Alignment.bottomCenter,
        offset: Offset(0, widget.below ? 8 : -8),
        child: Align(
          alignment: widget.below
              ? Alignment.topCenter
              : Alignment.bottomCenter,
          child: MouseRegion(
            onEnter: (_) => _open(),
            onExit: (_) => _closeSoon(),
            child: _MappingHoverCard(
              mapping: m,
              onApprove: widget.onApprove,
              onNotApplicable: widget.onNotApplicable,
              onDone: () {
                if (_portal.isShowing) _portal.hide();
              },
            ),
          ),
        ),
      ),
      child: CompositedTransformTarget(
        link: _link,
        child: MouseRegion(
          cursor: SystemMouseCursors.click,
          onEnter: (_) => _open(),
          onExit: (_) => _closeSoon(),
          child: GestureDetector(
            onTap: _open,
            child: Semantics(
              button: true,
              label: '${m.displayName}, ${m.status.label}',
              child: Container(
                key: Key('mapping-bubble-${m.id}'),
                width: _MappingBubble.size,
                height: _MappingBubble.size,
                padding: const EdgeInsets.all(3),
                decoration: BoxDecoration(
                  shape: BoxShape.circle,
                  border: Border.all(
                    color: _ring(
                      palette,
                      exploited: m.status == CpeMappingStatus.confirmed,
                    ),
                    width: 3,
                  ),
                  color: palette.surface,
                ),
                child: ClipOval(
                  child: AppIcon(m.displayName, size: _MappingBubble.size - 12),
                ),
              ),
            ),
          ),
        ),
      ),
    );
  }
}

/// What a person needs to decide: the name, what it was matched to, how sure the match is and why, how many devices,
/// and the buttons. Approve and Not applicable only for a mapping still awaiting review.
class _MappingHoverCard extends StatefulWidget {
  const _MappingHoverCard({
    required this.mapping,
    required this.onDone,
    this.onApprove,
    this.onNotApplicable,
  });

  final CpeMapping mapping;
  final VoidCallback onDone;
  final Future<void> Function(CpeMapping)? onApprove;
  final Future<void> Function(CpeMapping)? onNotApplicable;

  @override
  State<_MappingHoverCard> createState() => _MappingHoverCardState();
}

class _MappingHoverCardState extends State<_MappingHoverCard> {
  bool _busy = false;

  Future<void> _run(Future<void> Function(CpeMapping) action) async {
    setState(() => _busy = true);
    await action(widget.mapping);
    if (mounted) widget.onDone();
  }

  @override
  Widget build(BuildContext context) {
    final m = widget.mapping;
    final palette = context.palette;
    final awaiting = m.status == CpeMappingStatus.suggested;
    final versions = m.versions.take(3).join(', ');
    return Material(
      color: Colors.transparent,
      child: Container(
        key: const Key('mapping-hover-card'),
        width: 320,
        padding: const EdgeInsets.all(14),
        decoration: BoxDecoration(
          color: palette.surface,
          borderRadius: BorderRadius.circular(12),
          border: Border.all(color: palette.border),
          boxShadow: const [
            BoxShadow(blurRadius: 18, color: Color(0x66000000)),
          ],
        ),
        child: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                AppIcon(m.displayName, size: 30),
                const SizedBox(width: 10),
                Expanded(
                  child: Text(
                    m.displayName,
                    style: AppTheme.label(color: palette.text, size: 15),
                  ),
                ),
              ],
            ),
            const SizedBox(height: 8),
            Text(
              'Matched to  ${m.vendor ?? '?'}:${m.product ?? '?'}',
              style: TextStyle(color: palette.text),
            ),
            const SizedBox(height: 4),
            Text(
              '${m.status.label}  ·  ${_devices(m.hostCount)}'
              '${m.knownExploitedCount > 0 ? '  ·  ${m.knownExploitedCount} exploited' : ''}',
              style: TextStyle(color: palette.muted, fontSize: 12.5),
            ),
            if (versions.isNotEmpty)
              Text(
                'Versions: $versions',
                style: TextStyle(color: palette.muted, fontSize: 12.5),
              ),
            if (m.cisaListedCount != null)
              Text(
                m.cisaListedCount == 0
                    ? 'CISA lists no exploited CVE under this vendor and product.'
                    : 'CISA lists ${m.cisaListedCount} exploited ${m.cisaListedCount == 1 ? 'CVE' : 'CVEs'} under this vendor and product (any version).',
                key: const Key('mapping-cisa-line'),
                style: TextStyle(
                  color: m.cisaListedCount == 0 ? palette.muted : palette.red,
                  fontSize: 12.5,
                ),
              ),
            const SizedBox(height: 6),
            Text(
              'Confidence: ${m.confidence.label}${m.confidenceReason == null ? '' : ' — ${m.confidenceReason}'}',
              style: TextStyle(
                color: m.confidence == CpeConfidence.low
                    ? palette.danger
                    : palette.muted,
                fontSize: 12.5,
              ),
            ),
            const SizedBox(height: 10),
            Wrap(
              spacing: 8,
              runSpacing: 6,
              crossAxisAlignment: WrapCrossAlignment.center,
              children: [
                if (awaiting && widget.onApprove != null)
                  PrimaryButton(
                    label: 'Approve',
                    busy: _busy,
                    onPressed: _busy ? null : () => _run(widget.onApprove!),
                  ),
                if (awaiting && widget.onNotApplicable != null)
                  SecondaryButton(
                    label: 'Not applicable',
                    onPressed: _busy
                        ? null
                        : () => _run(widget.onNotApplicable!),
                  ),
                LinkText(
                  label: 'Open in CVE Mapping',
                  onTap: () => context.go(
                    Routes.vulnerabilitiesMappingFor(status: m.status.name),
                  ),
                ),
              ],
            ),
          ],
        ),
      ),
    );
  }
}
