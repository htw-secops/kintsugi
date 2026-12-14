import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';

import '../../core/router/app_router.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/vulnerability.dart';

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
/// Nothing is decided here: every figure is read off a row, and approving happens on the CVE Mapping screen.
class MappingReview {
  const MappingReview({
    required this.awaiting,
    required this.awaitingDevices,
    required this.exploited,
    required this.exploitedDevices,
    required this.top,
  });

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
    // The longest first: the rows that touch the most devices are the ones a mistake costs most on.
    int byDevices(CpeMapping a, CpeMapping b) =>
        b.hostCount.compareTo(a.hostCount);
    final top = [
      ...exploited..sort(byDevices),
      ...awaiting..sort(byDevices),
    ].take(5).toList();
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

  /// Up to five rows to show, exploited ones first, each group by devices.
  final List<CpeMapping> top;

  bool get isEmpty => awaiting == 0 && exploited == 0;
}

String _devices(int n) => n == 1 ? '1 device' : '$n devices';

/// The Autonomy page's "CVE mappings to check" card: the counts, the few rows that matter most, and buttons that
/// open the CVE Mapping screen already filtered, where the approving is done.
class MappingReviewCard extends StatelessWidget {
  const MappingReviewCard({super.key, required this.review});

  final MappingReview review;

  @override
  Widget build(BuildContext context) {
    final r = review;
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
                'A mapping says which NVD product an application is. A wrong one puts devices on the wrong CVEs, '
                'and an exploited one shows up in the KEV backlog.',
              ),
              const SizedBox(height: 10),
              if (r.isEmpty)
                const Text(
                  'Nothing to check: every mapping has been decided and none of them has an exploited CVE open.',
                )
              else ...[
                Text(
                  '${r.awaiting} awaiting review, on ${_devices(r.awaitingDevices)} (device counts overlap)',
                  key: const Key('mapping-review-awaiting'),
                ),
                Text(
                  '${r.exploited} confirmed with an exploited CVE, on ${_devices(r.exploitedDevices)}',
                  key: const Key('mapping-review-exploited'),
                ),
                const SizedBox(height: 4),
                const HintText(
                  'What an awaiting mapping would add to the exploited count is not known until it is confirmed, '
                  'so it is ranked by how many devices it covers.',
                ),
                const SizedBox(height: 8),
                for (final m in r.top)
                  Padding(
                    padding: const EdgeInsets.only(top: 4),
                    child: Text(
                      '•  ${m.displayName}  →  ${m.vendor ?? '?'}:${m.product ?? '?'}  ·  ${_devices(m.hostCount)}'
                      '${m.knownExploitedCount > 0 ? '  ·  ${m.knownExploitedCount} exploited' : ''}'
                      '  ·  ${m.status.label}',
                    ),
                  ),
                const SizedBox(height: 12),
                Wrap(
                  spacing: 8,
                  runSpacing: 8,
                  children: [
                    if (r.awaiting > 0)
                      PrimaryButton(
                        label: 'Review ${r.awaiting} awaiting',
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
