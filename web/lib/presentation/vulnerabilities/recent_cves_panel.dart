import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/cve_impact.dart';
import '../../domain/usecases/vulnerability_usecases.dart';

/// The CVEs CISA or VulnCheck listed lately, each with the same yes or no as the "Are we impacted?" box, worst first, so the whole list
/// can be read at a glance. Clicking a row sends its CVE to the box above, which opens the explanation.
class RecentCvesPanel extends StatefulWidget {
  const RecentCvesPanel({super.key, required this.onOpen});

  final ValueChanged<String> onOpen;

  @override
  State<RecentCvesPanel> createState() => _RecentCvesPanelState();
}

class _RecentCvesPanelState extends State<RecentCvesPanel> {
  List<CveImpactListItem>? _items;
  String? _error;
  bool _busy = false;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load() async {
    setState(() {
      _busy = true;
      _error = null;
    });
    try {
      final items = await locator<GetCveImpactList>()();
      if (mounted) setState(() => _items = items);
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final items = _items;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Row(
          children: [
            const Expanded(
              child: HintText(
                'Every CVE CISA or VulnCheck listed as exploited in the last 14 days; each row says which list. '
                'Confirmed means it was found on this fleet. Assumed means Kintsugi cannot prove it is not here. '
                'Click a row to see why.',
              ),
            ),
            SecondaryButton(label: 'Reload', onPressed: _busy ? null : _load),
          ],
        ),
        const SizedBox(height: 12),
        if (_error != null) ...[
          AlertBox.error(_error!),
          const SizedBox(height: 12),
        ],
        if (items == null)
          EmptyPanel(_error == null ? 'Loading…' : 'Could not load the list.')
        else if (items.isEmpty)
          const EmptyPanel(
            'Neither list added anything in the last 14 days, or the catalogue has not loaded yet.',
          )
        else
          for (final item in items) ...[
            _Row(item: item, onOpen: widget.onOpen),
            const SizedBox(height: 8),
          ],
      ],
    );
  }
}

class _Row extends StatelessWidget {
  const _Row({required this.item, required this.onOpen});

  final CveImpactListItem item;
  final ValueChanged<String> onOpen;

  @override
  Widget build(BuildContext context) {
    final what = [item.vendor, item.product].whereType<String>().join(' ');
    return SizedBox(
      width: double.infinity,
      child: KintsugiPanel(
        child: InkWell(
          onTap: () => onOpen(item.cveId),
          child: Padding(
            padding: const EdgeInsets.all(12),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Wrap(
                  spacing: 10,
                  runSpacing: 6,
                  crossAxisAlignment: WrapCrossAlignment.center,
                  children: [
                    Text(
                      item.cveId,
                      style: Theme.of(context).textTheme.titleSmall,
                    ),
                    StatusChip(
                      item.impacted ? 'IMPACTED' : 'NOT IMPACTED',
                      statusKey: item.impacted ? 'check-failed' : 'up-to-date',
                    ),
                    StatusChip.neutral(switch (item.basis) {
                      ImpactBasis.confirmed => 'Confirmed',
                      ImpactBasis.assumed => 'Assumed',
                      ImpactBasis.checked => 'Checked',
                    }),
                    for (final list in item.listedBy) StatusChip.neutral(list),
                    if (item.cvssScore != null)
                      HintText('CVSS ${item.cvssScore!.toStringAsFixed(1)}'),
                    if (item.listed != null) LocalTimestamp(item.listed),
                  ],
                ),
                if (what.isNotEmpty || item.name != null) ...[
                  const SizedBox(height: 4),
                  Text(item.name ?? what),
                ],
                const SizedBox(height: 2),
                HintText(item.reason),
              ],
            ),
          ),
        ),
      ),
    );
  }
}
