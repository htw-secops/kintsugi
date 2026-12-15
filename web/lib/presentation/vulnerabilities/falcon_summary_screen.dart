import 'package:flutter/material.dart';

import 'package:go_router/go_router.dart';

import '../../core/di/locator.dart';
import '../../core/router/app_router.dart';
import '../../core/network/api_exception.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/kev_findings.dart';
import '../../domain/usecases/host_usecases.dart';

/// What CrowdStrike Falcon reports as known-exploited (CISA KEV) and still open, as the last sync held it.
///
/// Read-only: the connection itself is set up on the server. The counts are what the held rows add up to, so they
/// are only as fresh as the last sync, which the first panel says.
class FalconSummaryScreen extends StatefulWidget {
  const FalconSummaryScreen({super.key});

  @override
  State<FalconSummaryScreen> createState() => _FalconSummaryScreenState();
}

class _FalconSummaryScreenState extends State<FalconSummaryScreen> {
  FalconSummary? _summary;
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
      final summary = await locator<GetFalconSummary>()();
      if (mounted) setState(() => _summary = summary);
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final summary = _summary;
    return PageScaffold(
      title: 'CrowdStrike',
      subtitle: 'Known-exploited vulnerabilities that CrowdStrike Falcon still reports as open, as the last sync saw '
          'them. Reload re-reads what Kintsugi holds. It does not ask Falcon again.',
      children: [
        SectionHeader(
          title: 'Open Findings',
          actions: [SecondaryButton(label: 'Reload', onPressed: _busy ? null : _load)],
        ),
        if (_error != null) ...[AlertBox.error(_error!), const SizedBox(height: 12)],
        if (summary == null)
          EmptyPanel(_error == null ? 'Loading…' : 'Could not load the summary.')
        else ...[
          _SyncPanel(summary: summary),
          const SizedBox(height: 12),
          Wrap(
            spacing: 12,
            runSpacing: 12,
            children: [
              _Tile(label: 'Open findings', value: summary.openFindings),
              _Tile(label: 'Devices affected', value: summary.hostsOpen),
              _Tile(
                label: 'Overdue findings',
                value: summary.overdueFindings,
                hint: 'Found by Falcon more than 14 days ago',
                warn: summary.overdueFindings > 0,
              ),
              _Tile(label: 'Devices overdue', value: summary.hostsOverdue, warn: summary.hostsOverdue > 0),
              _Tile(
                label: 'Mismatches',
                value: summary.mismatches,
                hint: 'Kintsugi says compliant, Falcon still open after ${summary.graceHours} h',
                warn: summary.mismatches > 0,
              ),
              _Tile(label: 'With a known fix', value: summary.withFix, hint: 'Names a KB or a fixed version'),
              _Tile(
                label: 'Falcon devices not in Kintsugi',
                value: summary.unmatched,
                hint: 'Not enrolled here, or no matching serial or name',
              ),
              _Tile(label: 'Old device records', value: summary.staleDuplicates, hint: 'Reinstalled devices, not counted'),
            ],
          ),
          const SizedBox(height: 20),
          const SectionHeader(title: 'Most Widespread CVEs'),
          if (summary.topCves.isEmpty)
            const EmptyPanel('No open finding is held.')
          else
            for (final cve in summary.topCves) ...[
              _CveRow(cve: cve),
              const SizedBox(height: 8),
            ],
        ],
      ],
    );
  }
}

class _SyncPanel extends StatelessWidget {
  const _SyncPanel({required this.summary});

  final FalconSummary summary;

  @override
  Widget build(BuildContext context) {
    final failed = summary.lastSyncStatus == 'error';
    final never = summary.lastSyncUtc == null && summary.lastSyncStatus == null;
    // Not connected and not failed: never synced, or Falcon was switched off (or lost its credentials) after a good
    // sync. The server removes a switched-off source's rows and records nothing, so the zeros below mean nothing.
    final unknown = !summary.connected && !failed;
    return KintsugiPanel(
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Wrap(
              spacing: 10,
              runSpacing: 6,
              crossAxisAlignment: WrapCrossAlignment.center,
              children: [
                Text('Last sync', style: Theme.of(context).textTheme.titleMedium),
                if (summary.connected)
                  const StatusChip('Connected', statusKey: 'compliant')
                else if (failed)
                  const StatusChip('Last sync failed', statusKey: 'patch-failed')
                else
                  const StatusChip('Not connected', statusKey: 'check-failed'),
                LocalTimestamp(summary.lastSyncUtc),
              ],
            ),
            if (unknown) ...[
              const SizedBox(height: 6),
              HintText('${never ? 'Falcon has not synced yet' : 'Falcon is not connected'}, so the numbers below are not '
                  'known. "Nothing open" here does not mean nothing is open.'),
            ],
            if (unknown) ...[
              const SizedBox(height: 12),
              const _SetupSteps(),
            ],
            if (failed && summary.lastError != null) ...[
              const SizedBox(height: 6),
              HintText('${summary.lastError}. The counts below are from an earlier sync and may be out of date.'),
            ],
          ],
        ),
      ),
    );
  }
}

/// What to do when Falcon is not connected. Kintsugi works without it: it is a second opinion, so the steps say
/// that first and then where the connection is set up.
class _SetupSteps extends StatelessWidget {
  const _SetupSteps();

  @override
  Widget build(BuildContext context) => Column(
        key: const Key('falcon-setup-steps'),
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          const HintText('Kintsugi works without CrowdStrike. Connecting it adds a second opinion and shows '
              'devices Kintsugi cannot see.'),
          const SizedBox(height: 6),
          const Text('1. Open CrowdStrike settings and switch it on.'),
          const Text('2. Save the client ID and the client secret.'),
          const Text('3. Wait for the next sync. This page then shows the result.'),
          const SizedBox(height: 8),
          SecondaryButton(
            label: 'Open CrowdStrike settings',
            onPressed: () => GoRouter.maybeOf(context)?.go(Routes.settingsFalcon),
          ),
        ],
      );
}

class _Tile extends StatelessWidget {
  const _Tile({required this.label, required this.value, this.hint, this.warn = false});

  final String label;
  final int value;
  final String? hint;
  final bool warn;

  @override
  Widget build(BuildContext context) => SizedBox(
        width: 220,
        child: KintsugiPanel(
          child: Padding(
            padding: const EdgeInsets.all(14),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text(
                  '$value',
                  style: Theme.of(context).textTheme.headlineSmall?.copyWith(
                        color: warn ? Theme.of(context).colorScheme.error : null,
                      ),
                ),
                const SizedBox(height: 2),
                Text(label, style: Theme.of(context).textTheme.bodyMedium),
                if (hint != null) ...[const SizedBox(height: 4), HintText(hint!)],
              ],
            ),
          ),
        ),
      );
}

class _CveRow extends StatelessWidget {
  const _CveRow({required this.cve});

  final FalconCveCount cve;

  @override
  Widget build(BuildContext context) => KintsugiPanel(
        child: Padding(
          padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 12),
          child: Wrap(
            spacing: 14,
            runSpacing: 6,
            crossAxisAlignment: WrapCrossAlignment.center,
            children: [
              CodeText(cve.cve),
              Text('${cve.hosts} device(s)'),
              if (cve.oldestFoundUtc != null) ...[const HintText('oldest found'), LocalTimestamp(cve.oldestFoundUtc)],
            ],
          ),
        ),
      );
}
