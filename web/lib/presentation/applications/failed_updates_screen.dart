import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/platform/page_navigator.dart';
import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/patch_failure.dart';
import '../../domain/usecases/patch_failure_usecases.dart';
import 'failed_updates_bloc.dart';
import 'widgets/instructions_panel.dart';
import 'widgets/repair_draft_panel.dart';

/// Every upgrade an agent tried to apply and could not — the other half of the Applications menu.
///
/// The Applications screen answers "what is installed and what is available"; this one answers
/// "what did the fleet try to do and fail at". A row expands into the same [InstructionsPanel] the
/// Applications screen uses, so repairing a script here is the identical flow — edit the
/// instructions or the script, send to the AI, save, sign — with one difference: the instructions
/// arrive already carrying the failure's own output and the current script, composed server-side.
class FailedUpdatesScreen extends StatelessWidget {
  const FailedUpdatesScreen({super.key, this.initialHostName});

  /// A host to narrow the table to on arrival, from the Hosts page's failed-patch count.
  final String? initialHostName;

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => FailedUpdatesBloc(
          getFailures: locator<GetPatchFailures>(),
          dismissFailure: locator<DismissPatchFailure>(),
          reverifyFailures: locator<ReverifyPatchFailures>(),
        )
          ..add(const FailedUpdatesRequested())
          ..add(FailedUpdatesFiltersChanged(FailedUpdateFilters(hostName: initialHostName ?? 'all'))),
        child: const _FailedUpdatesView(),
      );
}

class _FailedUpdatesView extends StatelessWidget {
  const _FailedUpdatesView();

  @override
  Widget build(BuildContext context) =>
      const BlocBuilder<FailedUpdatesBloc, FailedUpdatesState>(builder: _build);

  static Widget _build(BuildContext context, FailedUpdatesState state) {
    void reload() =>
        context.read<FailedUpdatesBloc>().add(const FailedUpdatesRequested(showSpinner: false));

    return PageScaffold(
      title: 'Failed Updates',
      children: [
        SectionHeader(
          title: 'Upgrades That Failed On A Host',
          hints: const [
            HintText('Re-verify closes failures the host has already fixed. It does not rescan the device.'),
          ],
          actions: [
            PrimaryButton(
              label: 'Re-verify All Outstanding',
              busy: state.reverifying,
              onPressed: state.reverifying || state.outstandingCount == 0
                  ? null
                  : () => context.read<FailedUpdatesBloc>().add(const FailedUpdatesReverifyRequested()),
            ),
            SecondaryButton(label: 'Reload', onPressed: reload),
          ],
        ),
        Text(
          state.loading && state.failures.isEmpty
              ? 'Loading...'
              : '${state.outstandingCount} outstanding'
                  '${state.repairingCount == 0 ? '' : ' · ${state.repairingCount} being repaired by Kintsugi'}',
          style: Theme.of(context).textTheme.bodyMedium?.copyWith(color: context.palette.muted),
        ),
        const SizedBox(height: 12),
        if (state.error case final error? when error.isNotEmpty) AlertBox.error(error),
        if (state.notice case final notice? when notice.isNotEmpty)
          AlertBox.success(
            notice,
            // The approval pull request, re-stated here because signing closed the panel that would
            // have shown it — see `SignedScriptOutcome`.
            child: state.noticeLinkUrl == null
                ? null
                : LinkText(
                    label: 'View pull request',
                    onTap: () => locator<PageNavigator>().go(state.noticeLinkUrl!),
                  ),
          ),
        if (state.loading && state.failures.isEmpty)
          const EmptyPanel('Loading failed updates...')
        else if (state.failures.isEmpty)
          const EmptyPanel(
            'No agent has reported a failed update. Nothing has gone wrong, or nothing has been '
            'patched yet.',
          )
        else
          _FailuresTable(state: state, onServerStateChanged: reload),
      ],
    );
  }
}

class _FailuresTable extends StatelessWidget {
  const _FailuresTable({required this.state, required this.onServerStateChanged});

  final FailedUpdatesState state;
  final VoidCallback onServerStateChanged;

  @override
  Widget build(BuildContext context) {
    final bloc = context.read<FailedUpdatesBloc>();
    final rows = state.visibleRows;

    final columns = [
      TableColumnSpec(
        label: 'Application',
        width: const FlexColumnWidth(1.4),
        filter: SearchField(
          value: state.filters.search,
          hintText: 'Search name, host or output...',
          onChanged: (value) =>
              bloc.add(FailedUpdatesFiltersChanged(state.filters.copyWith(search: value))),
        ),
      ),
      TableColumnSpec(
        label: 'Host',
        width: const FlexColumnWidth(1.2),
        filter: KintsugiDropdown<String>(
          value: state.filters.hostName,
          items: ['all', ...state.allHostNames],
          labelOf: (value) => value == 'all' ? 'All hosts' : value,
          onChanged: (value) =>
              bloc.add(FailedUpdatesFiltersChanged(state.filters.copyWith(hostName: value))),
        ),
      ),
      const TableColumnSpec(label: 'Platform', width: FlexColumnWidth(0.9)),
      const TableColumnSpec(label: 'Versions', width: FlexColumnWidth(1)),
      TableColumnSpec(
        label: 'Status',
        width: const FixedColumnWidth(190),
        filter: KintsugiDropdown<String>(
          value: state.filters.resolutionKey,
          items: failedUpdateResolutionOptions.keys.toList(),
          labelOf: (value) => failedUpdateResolutionOptions[value]!,
          onChanged: (value) =>
              bloc.add(FailedUpdatesFiltersChanged(state.filters.copyWith(resolutionKey: value))),
        ),
      ),
      // "Last Failed" over a timestamp, which is the date the whole screen sorts and reads on —
      // the API carries it as `lastFailedUtc`, rendered in the browser's own timezone.
      const TableColumnSpec(label: 'Last Failed', width: FlexColumnWidth(1.1)),
      const TableColumnSpec(label: 'Last Verified', width: FlexColumnWidth(1.1)),
      // Still 120 with one button left in it: `_labelFloor` floors this column at the width of
      // the word "ACTIONS", which is most of that already, so narrowing it buys the other columns
      // almost nothing and the table's own floor below assumes it did not move.
      const TableColumnSpec(label: 'Actions', width: FixedColumnWidth(140)),
    ];

    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        KintsugiTable(
          // Seven columns. The Versions cell carries two version strings stacked, and the output
          // preview in the Application cell is what wants the rest — below this the timestamp
          // column starts wrapping one value onto two lines.
          minWidth: 1150,
          columns: columns,
          toolbar: Row(
            children: [
              const Expanded(child: HintText('Search and filter from the column headers below.')),
              // Between the hint and Clear Filters: the one filter that is not a column, because
              // "is this the operating system or an application" is a different question from any
              // column's. It is how somebody finds why a host is not updating without reading rows.
              SizedBox(
                width: 250,
                child: KintsugiDropdown<String>(
                  value: state.filters.kindKey,
                  items: failedUpdateKindOptions.keys.toList(),
                  labelOf: (value) => failedUpdateKindOptions[value]!,
                  onChanged: (value) =>
                      bloc.add(FailedUpdatesFiltersChanged(state.filters.copyWith(kindKey: value))),
                ),
              ),
              const SizedBox(width: 12),
              if (state.filters.isActive)
                SecondaryButton(
                  label: 'Clear Filters',
                  onPressed: () =>
                      bloc.add(const FailedUpdatesFiltersChanged(FailedUpdateFilters())),
                ),
            ],
          ),
          rows: [
            for (final failure in rows)
              KintsugiTableRow(
                cells: _cells(context, failure),
                expanded: state.expandedId == failure.id
                    ? _FixPanel(
                        failure: failure,
                        dismissing: state.dismissingIds.contains(failure.id),
                        onServerStateChanged: onServerStateChanged,
                      )
                    : null,
              ),
          ],
        ),
        if (rows.isEmpty)
          const Padding(
            padding: EdgeInsets.only(top: 16),
            child: EmptyPanel('No failures match the current filters.'),
          ),
      ],
    );
  }

  List<Widget> _cells(BuildContext context, PatchFailure failure) {
    final bloc = context.read<FailedUpdatesBloc>();
    final expanded = state.expandedId == failure.id;

    return [
      _ApplicationCell(failure: failure),
      Text(failure.hostname),
      failure.platform == null ? const NoValue() : HintText(failure.platform!),
      _VersionsCell(failure: failure),
      _StatusCell(failure: failure),
      LocalTimestamp(failure.lastFailedUtc),
      failure.lastVerifiedUtc == null
          ? const HintText('never')
          : LocalTimestamp(failure.lastVerifiedUtc!),
      // Expanding is the only thing a row offers from here. Dismiss lives inside the panel
      // instead — see `_FailureDetails`.
      Row(
        mainAxisSize: MainAxisSize.min,
        children: [
          if (failure.isOutstanding)
            IconActionButton(
              icon: Icons.fact_check_outlined,
              tooltip: 'Re-verify against the last inventory',
              onPressed: state.reverifying
                  ? null
                  : () => bloc.add(FailedUpdatesReverifyRequested(
                        hostId: failure.hostId,
                        applicationName: failure.applicationName,
                      )),
            ),
          IconActionButton(
            icon: expanded ? Icons.expand_less : Icons.expand_more,
            tooltip: failure.isOperatingSystemUpdate
                ? 'Why this failed and what to do'
                : failure.canFix
                    ? 'Repair this script'
                    : 'Show the failure (no stored script to repair)',
            onPressed: () => bloc.add(FailedUpdateRowExpansionToggled(failure.id)),
          ),
        ],
      ),
    ];
  }
}

/// The application's name, with the first line of what the run reported under it.
///
/// A preview rather than the whole output: the full text is in the expanded panel, and a cell that
/// grew to a script's entire stderr would make the table unreadable — but a row saying only
/// "Ollama failed" tells a reader nothing they can scan, and scanning is how four hosts failing on
/// the same "Permission denied" gets noticed as one problem.
class _ApplicationCell extends StatelessWidget {
  const _ApplicationCell({required this.failure});

  final PatchFailure failure;

  @override
  Widget build(BuildContext context) => Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        mainAxisSize: MainAxisSize.min,
        children: [
          Row(
            mainAxisSize: MainAxisSize.min,
            children: [
              Flexible(child: Text(failure.title)),
              // Says so on the row itself: "Windows" under Application does not tell a reader it is
              // the operating system and not a program of that name.
              if (failure.isOperatingSystemUpdate) ...[
                const SizedBox(width: 8),
                const StatusChip('OS update', statusKey: 'os-update'),
              ],
            ],
          ),
          const SizedBox(height: 2),
          // For an operating system update, the reason in plain words rather than the installer's
          // first line of output, which is rarely the one that says what happened.
          if (failure.causeTitle case final cause?)
            Text(
              cause,
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
              style: Theme.of(context).textTheme.bodySmall?.copyWith(color: context.palette.action),
            )
          else
            Text(
              _firstLine(failure.details),
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
              style: AppTheme.mono(color: context.palette.muted, size: 11.5),
            ),
        ],
      );

  static String _firstLine(String details) {
    for (final line in details.split('\n')) {
      final trimmed = line.trim();
      // Skips the truncation notice the agent prepends when it cut the head off — it is about the
      // reporting, not about the failure.
      if (trimmed.isNotEmpty && !trimmed.startsWith('... [truncated')) return trimmed;
    }
    return details.trim();
  }
}

class _VersionsCell extends StatelessWidget {
  const _VersionsCell({required this.failure});

  final PatchFailure failure;

  @override
  Widget build(BuildContext context) {
    final installed = failure.installedVersion;
    final attempted = failure.attemptedVersion;
    if (installed == null && attempted == null) return const NoValue();

    return Text('${installed ?? '?'} → ${attempted ?? '?'}');
  }
}

class _StatusCell extends StatelessWidget {
  const _StatusCell({required this.failure});

  final PatchFailure failure;

  @override
  Widget build(BuildContext context) {
    // The server's reason class sits under the chip, so a glance at the column says both whether a
    // row is still a problem and what kind of problem it was.
    final shared = failure.isOutstanding && failure.sameFailureCount > 1
        ? 'Same failure on ${failure.sameFailureCount} devices'
        : null;
    Widget withReason(Widget chip) => failure.categoryLabel == null && shared == null
        ? chip
        : Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            mainAxisSize: MainAxisSize.min,
            children: [
              chip,
              if (failure.categoryLabel != null) ...[const SizedBox(height: 4), HintText(failure.categoryLabel!)],
              if (shared != null) ...[const SizedBox(height: 2), HintText(shared)],
            ],
          );

    if (!failure.isOutstanding) {
      return withReason(StatusChip(
        failure.resolution.label,
        statusKey: failure.resolution.name == 'patchSucceeded' || failure.isFalsePositive
            ? 'patch-succeeded'
            : 'dismissed',
      ));
    }

    // The count, not the word "failed": "failing, 40 times" is what separates a blip from a broken
    // script, and it is the number a reader wants before they open anything.
    final failed = StatusChip(
      failure.isRepeating ? 'Failed ×${failure.failureCount}' : 'Failed',
      statusKey: 'patch-failed',
    );
    // A repair waiting for a signature is the one thing on this row somebody can finish in a minute,
    // so it says so before the row is opened.
    return withReason(failure.hasRepairDraft
        ? Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            mainAxisSize: MainAxisSize.min,
            children: [failed, const SizedBox(height: 4), const StatusChip('Repair drafted', statusKey: 'review-sign')],
          )
        : failed);
  }
}

/// What a row expands into: the failure in full, then the same panel the Applications screen uses
/// to research, edit, save and sign a script.
class _FixPanel extends StatelessWidget {
  const _FixPanel({
    required this.failure,
    required this.dismissing,
    required this.onServerStateChanged,
  });

  final PatchFailure failure;
  final bool dismissing;
  final VoidCallback onServerStateChanged;

  @override
  Widget build(BuildContext context) => Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          if (failure.isOperatingSystemUpdate) ...[
            _OsFailureWhy(failure: failure),
            const SizedBox(height: 16),
          ],
          _FailureDetails(failure: failure, dismissing: dismissing),
          const SizedBox(height: 20),
          // Above the instructions panel: when a draft is waiting, reviewing it is the quicker way to
          // the same signature, and the panel below stays for a repair of one's own.
          if (failure.hasRepairDraft) ...[
            RepairDraftPanel(
              key: ValueKey('repair-draft-${failure.id}'),
              failureId: failure.id,
              onSigned: (outcome) => context.read<FailedUpdatesBloc>().add(FailedUpdateScriptSigned(failure.id, outcome)),
            ),
            const SizedBox(height: 20),
          ],
          if (failure.canFix && failure.isPackageManagerManaged)
            const Padding(
              padding: EdgeInsets.only(bottom: 12),
              child: AlertBox.info(
                'This application is managed by a package manager, so its upgrade script is one '
                'fixed text shared by every application that manager handles — the server writes '
                'it, and no AI is involved. There is no "Send to AI" for it here, because a repair '
                'aimed at one host would change what the whole fleet runs. Edit the script below '
                'and sign it if it needs changing.',
              ),
            ),
          if (failure.canFix)
            InstructionsPanel(
              // Keyed on the failure, so collapsing one row and opening another rebuilds the panel
              // rather than reusing the previous row's blocs and text controllers.
              key: ValueKey(failure.id),
              applicationName: failure.applicationName,
              platform: failure.platform!,
              // What makes this the *repair* flow rather than the research one: the prompt route
              // composes the brief — this failure's output and the current script — server-side and
              // returns it appended to the ordinary instructions.
              patchFailureId: failure.id,
              onServerStateChanged: onServerStateChanged,
              // Signing is what takes the row off the queue — not saving. An unsigned script is one
              // no agent will run, so a fix that was saved and not signed leaves the failure live,
              // and the row should keep saying so.
              onScriptSigned: (outcome) => context
                  .read<FailedUpdatesBloc>()
                  .add(FailedUpdateScriptSigned(failure.id, outcome)),
            )
          else if (!failure.isOperatingSystemUpdate)
            const AlertBox.info(
              'There is no stored upgrade script for this application any more, so there is nothing '
              'to repair here. Research a path for it on the Currently Installed screen first.',
            ),
        ],
      );
}

/// Why an operating system update failed and what to do, above the raw output. The reason is read
/// from that output by the server, so the same wording reaches every screen that shows the failure.
class _OsFailureWhy extends StatelessWidget {
  const _OsFailureWhy({required this.failure});

  final PatchFailure failure;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final style = Theme.of(context).textTheme.bodyMedium;

    return Container(
      width: double.infinity,
      padding: const EdgeInsets.all(14),
      decoration: BoxDecoration(
        color: palette.accentWash(0.06),
        border: Border.all(color: palette.action),
        borderRadius: BorderRadius.circular(4),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          SubHeadingTight('Why ${failure.title} failed on ${failure.hostname}'),
          const SizedBox(height: 6),
          Text(
            failure.causeTitle ?? 'The update ran and failed',
            style: style?.copyWith(fontWeight: FontWeight.w700, color: palette.action),
          ),
          if (failure.causeExplanation case final explanation?) ...[
            const SizedBox(height: 4),
            Text(explanation, style: style),
          ],
          if (failure.suggestedFix case final fix?) ...[
            const SizedBox(height: 10),
            const SubHeadingTight('What to do'),
            const SizedBox(height: 4),
            Text(fix, style: style),
          ],
        ],
      ),
    );
  }
}

class _FailureDetails extends StatelessWidget {
  const _FailureDetails({required this.failure, required this.dismissing});

  final PatchFailure failure;

  /// Whether this failure's dismissal is in flight — the button spins rather than disappearing,
  /// because dismissing is what closes the panel it is drawn in.
  final bool dismissing;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;

    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        const SubHeadingTight('What the run reported'),
        const SizedBox(height: 6),
        Wrap(
          spacing: 18,
          runSpacing: 6,
          children: [
            _Fact(label: 'Host', child: Text(failure.hostname)),
            if (failure.serialNumber case final serial?) _Fact(label: 'Serial', child: CodeText(serial)),
            _Fact(label: 'First failed', child: LocalTimestamp(failure.firstFailedUtc)),
            _Fact(label: 'Last failed', child: LocalTimestamp(failure.lastFailedUtc)),
            _Fact(label: 'Attempts', child: Text('${failure.failureCount}')),
            if (failure.resolvedUtc case final resolved?)
              _Fact(label: failure.resolution.label, child: LocalTimestamp(resolved)),
            if (failure.hasScript)
              _Fact(
                label: 'Stored script',
                child: Text(failure.scriptSigned ? 'Signed' : 'Unsigned — no agent will run it'),
              ),
          ],
        ),
        const SizedBox(height: 12),
        Container(
          width: double.infinity,
          constraints: const BoxConstraints(maxHeight: 260),
          padding: const EdgeInsets.all(14),
          decoration: BoxDecoration(
            color: palette.accentWash(0.04),
            border: Border.all(color: palette.border),
            borderRadius: BorderRadius.circular(4),
          ),
          child: SingleChildScrollView(
            // Text, not SelectableText: the app-wide SelectionArea in main.dart already makes this
            // selectable, and a SelectableText inside one is a selection *island* that a drag
            // starting outside it stops at — which here would exclude the output, the one thing
            // anybody expands this row to copy.
            child: Text(failure.details, style: AppTheme.mono(color: palette.text, size: 12.5)),
          ),
        ),
        // Dismiss sits here, under the output and at the far end of it, rather than in the row's
        // Actions cell: it is irreversible from this screen, and a tick beside the expand chevron
        // was one mis-aimed click away from burying a live failure nobody had read. Reaching it
        // now means having opened the row and scrolled past what the run actually said.
        if (failure.isOutstanding)
          Align(
            alignment: Alignment.centerRight,
            child: IconActionButton(
              icon: Icons.check,
              tooltip: dismissing ? 'Dismissing...' : 'Dismiss this failure',
              busy: dismissing,
              onPressed: () =>
                  context.read<FailedUpdatesBloc>().add(FailedUpdateDismissed(failure.id)),
            ),
          ),
      ],
    );
  }
}

class _Fact extends StatelessWidget {
  const _Fact({required this.label, required this.child});

  final String label;
  final Widget child;

  @override
  Widget build(BuildContext context) => Row(
        mainAxisSize: MainAxisSize.min,
        children: [
          Text(
            '${label.toUpperCase()}  ',
            style: AppTheme.label(color: context.palette.muted, size: 9.9,),
          ),
          child,
        ],
      );
}
