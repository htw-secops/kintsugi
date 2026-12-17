import 'package:flutter/material.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/cve_impact.dart';
import '../../domain/usecases/vulnerability_usecases.dart';

/// "Are we impacted by this CVE?" Type an id, get a yes or no.
///
/// The answer is deliberately lopsided. A "yes" is shown whenever Kintsugi cannot prove a "no", and the card says whether the
/// yes is confirmed (a real match) or assumed (nothing could be ruled out). Clicking the verdict opens the explanation:
/// why, the evidence per source, and what to fix.
final _cveShape = RegExp(r'^CVE-\d{4}-\d{4,}$', caseSensitive: false);

class CveImpactCard extends StatefulWidget {
  const CveImpactCard({super.key});

  @override
  State<CveImpactCard> createState() => CveImpactCardState();
}

/// Public so the recently-listed tab can ask the card to check a row's CVE and show the full explanation.
class CveImpactCardState extends State<CveImpactCard> {
  final _id = TextEditingController();
  CveImpact? _impact;
  String? _error;
  bool _busy = false;
  bool _open = false;

  @override
  void dispose() {
    _id.dispose();
    super.dispose();
  }

  /// Fills in [id], checks it and opens the explanation, and brings the card into view.
  void openFor(String id) {
    _id.text = id;
    _check(expand: true);
    Scrollable.ensureVisible(
      context,
      duration: const Duration(milliseconds: 250),
    );
  }

  Future<void> _check({bool expand = false}) async {
    final id = _id.text.trim();
    if (id.isEmpty || _busy) return;
    // The server refuses anything else with a bare 400, which reads as a fault. Say what to type instead.
    if (!_cveShape.hasMatch(id)) {
      setState(() {
        _error = 'Enter a CVE id, such as CVE-2026-12345.';
        _impact = null;
      });
      return;
    }
    setState(() {
      _busy = true;
      _error = null;
    });
    try {
      final impact = await locator<GetCveImpact>()(id);
      if (mounted) {
        setState(() {
          _impact = impact;
          _open = expand;
        });
      }
    } on ApiException catch (error) {
      if (mounted) {
        setState(() {
          _error = error.message;
          _impact = null;
        });
      }
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final impact = _impact;
    return KintsugiPanel(
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text(
              'Are we impacted?',
              style: Theme.of(context).textTheme.titleMedium,
            ),
            const SizedBox(height: 4),
            const HintText(
              'Enter a CVE id. The answer is a yes or a no. A no is only given when Kintsugi can prove it, so any doubt '
              'is a yes.',
            ),
            const SizedBox(height: 12),
            Row(
              children: [
                Expanded(
                  child: KintsugiTextField(
                    controller: _id,
                    hintText: 'CVE-2026-12345',
                    onEditingComplete: _check,
                  ),
                ),
                const SizedBox(width: 12),
                PrimaryButton(
                  label: 'Check',
                  onPressed: _busy ? null : _check,
                  busy: _busy,
                ),
              ],
            ),
            if (_error != null) ...[
              const SizedBox(height: 12),
              AlertBox.error(_error!),
            ],
            if (impact != null) ...[
              const SizedBox(height: 16),
              _Verdict(
                impact: impact,
                open: _open,
                onToggle: () => setState(() => _open = !_open),
              ),
              if (_open) _Explanation(impact: impact),
            ],
          ],
        ),
      ),
    );
  }
}

class _Verdict extends StatelessWidget {
  const _Verdict({
    required this.impact,
    required this.open,
    required this.onToggle,
  });

  final CveImpact impact;
  final bool open;
  final VoidCallback onToggle;

  static String _basisLabel(ImpactBasis basis) => switch (basis) {
    ImpactBasis.confirmed => 'Confirmed',
    ImpactBasis.assumed => 'Assumed',
    ImpactBasis.checked => 'Checked',
  };

  @override
  Widget build(BuildContext context) => InkWell(
    onTap: onToggle,
    child: Padding(
      padding: const EdgeInsets.symmetric(vertical: 8),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Expanded(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Wrap(
                  spacing: 10,
                  runSpacing: 6,
                  crossAxisAlignment: WrapCrossAlignment.center,
                  children: [
                    Text(
                      impact.cveId,
                      style: Theme.of(context).textTheme.titleMedium,
                    ),
                    StatusChip(
                      impact.impacted ? 'IMPACTED' : 'NOT IMPACTED',
                      statusKey: impact.impacted
                          ? 'check-failed'
                          : 'up-to-date',
                    ),
                    StatusChip.neutral(_basisLabel(impact.basis)),
                    if (impact.knownExploited)
                      const StatusChip('Exploited', statusKey: 'exploited'),
                  ],
                ),
                const SizedBox(height: 6),
                Text(impact.headline),
                const SizedBox(height: 4),
                HintText(open ? 'Click to hide why.' : 'Click to see why.'),
              ],
            ),
          ),
          Icon(open ? Icons.expand_less : Icons.expand_more),
        ],
      ),
    ),
  );
}

class _Explanation extends StatelessWidget {
  const _Explanation({required this.impact});

  final CveImpact impact;

  static String _resultLabel(ImpactResult result) => switch (result) {
    ImpactResult.found => 'Found',
    ImpactResult.clear => 'Clear',
    ImpactResult.notVisible => 'Not visible',
  };

  static String _resultKey(ImpactResult result) => switch (result) {
    ImpactResult.found => 'check-failed',
    ImpactResult.clear => 'up-to-date',
    ImpactResult.notVisible => 'update-available',
  };

  @override
  Widget build(BuildContext context) {
    final style = Theme.of(context).textTheme.titleSmall;
    final facts = <String>[
      if (impact.cvssScore != null)
        'CVSS ${impact.cvssScore!.toStringAsFixed(1)}${impact.cvssSeverity != null ? ' ${impact.cvssSeverity}' : ''}'
      else
        'No score yet',
      if (impact.vendor != null || impact.product != null)
        '${impact.vendor ?? ''} ${impact.product ?? ''}'.trim(),
      impact.knownExploited
          ? 'On CISA’s exploited list'
          : 'Not on CISA’s exploited list',
    ];
    return Padding(
      padding: const EdgeInsets.only(top: 8),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          const Divider(),
          Text('Why this answer', style: style),
          const SizedBox(height: 6),
          if (impact.reasons.isNotEmpty) ...[
            const Text(
              'Kintsugi cannot prove that no host is affected, so it says yes. What is missing:',
            ),
            const SizedBox(height: 4),
            for (final reason in impact.reasons)
              Padding(
                padding: const EdgeInsets.only(left: 12, top: 2),
                child: Text('• $reason'),
              ),
          ] else
            Text(impact.headline),
          const SizedBox(height: 16),
          Text('Evidence', style: style),
          const SizedBox(height: 6),
          for (final item in impact.evidence)
            Padding(
              padding: const EdgeInsets.symmetric(vertical: 4),
              child: Wrap(
                spacing: 10,
                runSpacing: 4,
                crossAxisAlignment: WrapCrossAlignment.center,
                children: [
                  SizedBox(width: 220, child: Text(item.source)),
                  StatusChip(
                    _resultLabel(item.result),
                    statusKey: _resultKey(item.result),
                  ),
                  ConstrainedBox(
                    constraints: const BoxConstraints(maxWidth: 520),
                    child: HintText(item.detail),
                  ),
                ],
              ),
            ),
          const SizedBox(height: 16),
          Text('What to fix', style: style),
          const SizedBox(height: 6),
          if (impact.fixes.isEmpty)
            HintText(
              impact.impacted
                  ? 'Nothing is matched to a host yet, so there is nothing to patch. Once the affected products are known, '
                        'check this CVE again.'
                  : 'Nothing. No host runs an affected version.',
            )
          else
            for (final fix in impact.fixes)
              Padding(
                padding: const EdgeInsets.symmetric(vertical: 2),
                child: Text(
                  switch (fix.updateState) {
                    ImpactUpdateState.none =>
                      '• ${fix.name} ${fix.version}: ${fix.hostCount} host(s). Kintsugi knows of no newer version, so there is nothing '
                          'to install yet. Mitigate it as the required action below says.',
                    ImpactUpdateState.available => '• ${fix.name} ${fix.version}: ${fix.hostCount} host(s). A newer version is available. Update it.',
                    ImpactUpdateState.unknown => '• ${fix.name} ${fix.version}: ${fix.hostCount} host(s). Update it to a fixed version.',
                  },
                ),
              ),
          if (impact.requiredAction != null) ...[
            const SizedBox(height: 6),
            HintText('CISA’s required action: ${impact.requiredAction}'),
          ],
          const SizedBox(height: 16),
          Text('The CVE', style: style),
          const SizedBox(height: 6),
          if (impact.name != null) Text(impact.name!),
          HintText(facts.join(' · ')),
          if (impact.kevDateAdded != null || impact.firstSeen != null) ...[
            const SizedBox(height: 4),
            Wrap(
              spacing: 16,
              children: [
                if (impact.kevDateAdded != null)
                  Row(
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      const HintText('CISA listed it '),
                      LocalTimestamp(impact.kevDateAdded),
                    ],
                  ),
                if (impact.firstSeen != null)
                  Row(
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      const HintText('Kintsugi first saw it '),
                      LocalTimestamp(impact.firstSeen),
                    ],
                  ),
              ],
            ),
          ],
          if (impact.summary != null) ...[
            const SizedBox(height: 6),
            HintText(impact.summary!),
          ],
        ],
      ),
    );
  }
}
