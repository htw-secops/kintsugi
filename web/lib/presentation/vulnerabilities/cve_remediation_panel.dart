import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:go_router/go_router.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/platform/page_navigator.dart';
import '../../core/router/app_router.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/cve_remediation.dart';
import 'vulnerabilities_bloc.dart';

/// What Kintsugi is doing about one CVE, and what to do about what it cannot fix: the detail panel's "Fixing it" and
/// "Containing it". Reads the open row's remediation off [VulnerabilitiesBloc], which loads it when the row expands.
///
/// Every sentence here comes from the server's own facts (the per-host status, CISA's action, the CVSS vector), except the
/// AI draft, which is labelled as one, cites its sources, and is shown as plain text only: never rendered as markdown or
/// HTML, and nothing here acts on it.
class CveRemediationPanel extends StatelessWidget {
  const CveRemediationPanel({super.key, required this.cveId});

  final String cveId;

  @override
  Widget build(BuildContext context) => BlocBuilder<VulnerabilitiesBloc, VulnerabilitiesState>(
        builder: (context, state) {
          final remediation = state.remediation;
          // Only this row's answer: the bloc drops it when another row opens, and this guards the frame in between.
          final mine = remediation != null && remediation.cveId.toUpperCase() == cveId.toUpperCase() ? remediation : null;

          if (mine == null) {
            if (state.remediationError != null) {
              return AlertBox.error(
                state.remediationError!,
                child: SecondaryButton(
                  label: 'Try again',
                  onPressed: () => context.read<VulnerabilitiesBloc>().add(VulnerabilityRemediationRequested(cveId)),
                ),
              );
            }

            return const Padding(
              padding: EdgeInsets.symmetric(vertical: 8),
              child: SizedBox(width: 18, height: 18, child: CircularProgressIndicator(strokeWidth: 2)),
            );
          }

          return Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              if (state.remediationError != null) AlertBox.error(state.remediationError!),
              _FixingIt(remediation: mine, raised: state.patchNowRaised, busy: state.remediationLoading),
              if (mine.needsContainment) ...[
                const SizedBox(height: 12),
                _ContainingIt(remediation: mine),
              ],
            ],
          );
        },
      );
}

String _hosts(int count) => count == 1 ? '1 host' : '$count hosts';

/// One fixed phrase per status. An exhaustive switch, so a new status fails to compile here rather than showing blank.
String statusWords(RemediationStatus status, {String? owner}) => switch (status) {
      RemediationStatus.patchNowRaised => 'Patch now is raised; the update installs after its five-minute warning',
      RemediationStatus.patchingOnSchedule => 'have a signed update waiting and take it in their normal cycle',
      RemediationStatus.distributionUpdates => 'get the fix from the distribution’s own updater',
      RemediationStatus.offline => 'have an update waiting but have not checked in for a day',
      RemediationStatus.inMaintenance => 'are in maintenance mode, so nothing is forced on them',
      RemediationStatus.waitingForSignature => 'have an update script nobody has signed yet',
      RemediationStatus.scriptFailing => 'are failing to run the update script',
      RemediationStatus.notResearched => 'have no update researched yet',
      RemediationStatus.noUpgradePath => 'cannot be updated by Kintsugi: research found no way',
      RemediationStatus.managedElsewhere => owner == null || owner.isEmpty
          ? 'are patched by another tool'
          : 'are patched by $owner, not Kintsugi',
      RemediationStatus.perUserInstall => 'have a per-user install, which Kintsugi does not update',
      RemediationStatus.serverWindow => 'are Windows Server, which is not updated unattended',
      RemediationStatus.diskFull => 'do not have room for the operating system update',
      RemediationStatus.noFixYet => 'have no update waiting',
      RemediationStatus.reviewFix => 'need a verified fix for the installed version',
    };

class _FixingIt extends StatelessWidget {
  const _FixingIt({required this.remediation, required this.raised, required this.busy});

  final CveRemediation remediation;
  final int? raised;
  final bool busy;

  static final _format = DateFormat('yyyy-MM-dd HH:mm');

  String _forcedSentence() {
    if (remediation.usesDetectionClock) {
      return 'Automatic patching requires a verified fix and an open detection older than 48 hours on that device.';
    }
    final from = remediation.forcedFromUtc;
    if (from == null) return 'The start date for automatic patching is unknown.';
    return 'Eligible for automatic patching from ${_format.format(from.toLocal())} if a verified fix is available.';
  }

  Future<void> _confirm(BuildContext context) async {
    final bloc = context.read<VulnerabilitiesBloc>();
    final count = remediation.patchNowHostCount;
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (dialogContext) => AlertDialog(
        backgroundColor: dialogContext.palette.surface,
        shape: RoundedRectangleBorder(
          borderRadius: BorderRadius.circular(6),
          side: BorderSide(color: dialogContext.palette.border),
        ),
        title: Text('Patch ${_hosts(count)} now?', style: Theme.of(dialogContext).textTheme.titleLarge),
        content: HintText(
          'Each of the ${_hosts(count)} is warned for five minutes, then installs the update. An operating system '
          'update restarts the computer, and the person at it can no longer delay it.',
        ),
        actions: [
          SecondaryButton(label: 'Cancel', onPressed: () => Navigator.of(dialogContext).pop(false)),
          PrimaryButton(label: 'Patch now', onPressed: () => Navigator.of(dialogContext).pop(true)),
        ],
      ),
    );
    if (confirmed == true) bloc.add(VulnerabilityPatchNowRequested(remediation.cveId));
  }

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final count = remediation.patchNowHostCount;
    final theme = Theme.of(context).textTheme;

    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        const SubHeadingTight('Fixing it'),
        if (remediation.coverageIncomplete)
          const HintText('Coverage is incomplete. Only current, confirmed detections are shown.'),
        Text(
          remediation.automaticallyForced
              ? _forcedSentence()
              : 'Kintsugi patches this in each host’s normal cycle.',
          style: theme.bodyMedium,
        ),
        const SizedBox(height: 8),
        Wrap(
          spacing: 12,
          runSpacing: 6,
          crossAxisAlignment: WrapCrossAlignment.center,
          children: [
            SecondaryButton(
              label: 'Patch now',
              busy: busy,
              tooltip: count > 0
                  ? 'Raises Patch now on ${_hosts(count)} with a signed update waiting.'
                  : remediation.usesDetectionClock
                      ? 'No eligible host has a verified fix waiting.'
                      : 'No host has a signed update waiting for it.',
              onPressed: count > 0 ? () => _confirm(context) : null,
            ),
            if (raised != null) HintText('Patch now raised on ${_hosts(raised!)}.'),
          ],
        ),
        const SizedBox(height: 8),
        for (final subject in remediation.subjects)
          Padding(
            padding: const EdgeInsets.only(top: 6),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text('${subject.displayName} ${subject.version}'.trim(), style: theme.bodyMedium?.copyWith(fontWeight: FontWeight.w600)),
                for (final entry in subject.statuses)
                  Padding(
                    padding: const EdgeInsets.only(left: 12, top: 2),
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text(
                          '${_hosts(entry.hostCount)}: ${statusWords(entry.status, owner: entry.owner)}',
                          // The theme's warning colour for what Kintsugi will not fix, so it reads as needing attention.
                          style: theme.bodyMedium?.copyWith(color: entry.status.isPatchable ? null : palette.amber),
                        ),
                        if (entry.hosts.isNotEmpty) _HostList(hosts: entry.hosts),
                      ],
                    ),
                  ),
              ],
            ),
          ),
      ],
    );
  }
}

/// How many hosts a status line shows before "Show all". Acrobat-sized CVEs hit ~280 hosts, and an expanded row that long
/// would bury the next CVE.
const _hostsShownFirst = 10;

/// The hosts behind one status line. State is local and this widget sits under one status line, so each line expands on
/// its own and collapses again when the row closes.
class _HostList extends StatefulWidget {
  const _HostList({required this.hosts});

  final List<RemediationHost> hosts;

  @override
  State<_HostList> createState() => _HostListState();
}

class _HostListState extends State<_HostList> {
  bool _all = false;

  // Fixed widths that sum to 890px, inside the ~1,100px panel at the default window: an intrinsic width would size to the
  // cells it holds and put the columns of one status line out of line with the next (see KintsugiTable).
  static const _widths = <int, TableColumnWidth>{
    0: FixedColumnWidth(220),
    1: FixedColumnWidth(200),
    2: FixedColumnWidth(160),
    3: FixedColumnWidth(170),
    4: FixedColumnWidth(140),
  };

  // "Asset status", never the register's product name: this repository is public and the register is the deployment's choice.
  static const _labels = ['Device', 'Last user', 'Assigned', 'Last online', 'Asset status'];

  Widget _cell(BuildContext context, String? value) => value == null || value.isEmpty
      ? const NoValue()
      : Text(value, style: Theme.of(context).textTheme.bodySmall, maxLines: 1, overflow: TextOverflow.ellipsis);

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final hosts = widget.hosts;
    final shown = _all ? hosts : hosts.take(_hostsShownFirst).toList();
    const pad = EdgeInsets.symmetric(vertical: 4, horizontal: 4);

    return Padding(
      padding: const EdgeInsets.only(left: 24, top: 4, bottom: 6),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          SingleChildScrollView(
            scrollDirection: Axis.horizontal,
            child: Table(
              columnWidths: _widths,
              defaultVerticalAlignment: TableCellVerticalAlignment.middle,
              children: [
                TableRow(
                  decoration: BoxDecoration(border: Border(bottom: BorderSide(color: palette.border))),
                  children: [
                    for (final label in _labels)
                      Padding(
                        padding: pad,
                        child: Text(label.toUpperCase(), style: Theme.of(context).textTheme.labelLarge),
                      ),
                  ],
                ),
                for (final host in shown)
                  TableRow(
                    children: [
                      Padding(
                        padding: pad,
                        child: Align(
                          alignment: Alignment.centerLeft,
                          child: LinkText(
                            label: host.hostname,
                            dense: true,
                            onTap: () => context.go(Routes.hostActivity(host.hostId)),
                          ),
                        ),
                      ),
                      Padding(padding: pad, child: Align(alignment: Alignment.centerLeft, child: _cell(context, host.lastLoggedInUser))),
                      Padding(padding: pad, child: Align(alignment: Alignment.centerLeft, child: _cell(context, host.assignedShortName))),
                      Padding(padding: pad, child: Align(alignment: Alignment.centerLeft, child: LocalTimestamp(host.lastSeenUtc))),
                      Padding(padding: pad, child: Align(alignment: Alignment.centerLeft, child: _cell(context, host.assetStatus))),
                    ],
                  ),
              ],
            ),
          ),
          if (hosts.length > _hostsShownFirst)
            Padding(
              padding: const EdgeInsets.only(top: 4),
              child: LinkText(
                label: _all ? 'Show fewer' : 'Show all ${hosts.length} hosts',
                onTap: () => setState(() => _all = !_all),
              ),
            ),
        ],
      ),
    );
  }
}

class _ContainingIt extends StatelessWidget {
  const _ContainingIt({required this.remediation});

  final CveRemediation remediation;

  static final _format = DateFormat('yyyy-MM-dd HH:mm');

  /// Opened only when it is https: a link that arrives from NVD or from a model is never followed otherwise.
  static void _open(String url) {
    final uri = Uri.tryParse(url);
    if (uri != null && uri.scheme == 'https' && uri.host.isNotEmpty) locator<PageNavigator>().openInNewTab(url);
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context).textTheme;
    final draft = remediation.draft;

    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        const SubHeadingTight('Containing it'),
        for (final (index, step) in remediation.steps.indexed)
          Padding(
            padding: const EdgeInsets.only(top: 4),
            child: Row(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                SizedBox(width: 24, child: Text('${index + 1}.', style: theme.bodyMedium)),
                Expanded(child: Text(step.text, style: theme.bodyMedium)),
                const SizedBox(width: 8),
                HintText(step.basis.label),
              ],
            ),
          ),
        if (remediation.references.isNotEmpty) ...[
          const SizedBox(height: 10),
          const HintText('Links'),
          for (final reference in remediation.references.where((r) => Uri.tryParse(r.url)?.scheme == 'https'))
            Padding(
              padding: const EdgeInsets.only(top: 2),
              child: Wrap(
                spacing: 8,
                children: [
                  LinkText(label: reference.url, onTap: () => _open(reference.url)),
                  if (reference.tags.isNotEmpty) HintText(reference.tags.join(', ')),
                ],
              ),
            ),
        ],
        if (draft != null) ...[
          const SizedBox(height: 10),
          HintText(
            'Drafted by AI from the sources it cites, ${_format.format(draft.draftedUtc.toLocal())}. Check them before acting.',
          ),
          for (final (index, step) in draft.steps.indexed)
            Padding(
              padding: const EdgeInsets.only(top: 4),
              child: Row(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  SizedBox(width: 24, child: Text('${index + 1}.', style: theme.bodyMedium)),
                  Expanded(child: Text(step, style: theme.bodyMedium)),
                ],
              ),
            ),
          for (final source in draft.sources.where((s) => Uri.tryParse(s)?.scheme == 'https'))
            Padding(
              padding: const EdgeInsets.only(top: 2),
              child: LinkText(label: source, onTap: () => _open(source)),
            ),
        ] else if (remediation.draftExpected) ...[
          const SizedBox(height: 10),
          const HintText('An AI draft of CVE-specific steps is written within the hour.'),
        ],
      ],
    );
  }
}
