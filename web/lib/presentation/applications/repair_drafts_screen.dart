import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/platform/page_navigator.dart';
import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/patch_failure.dart';
import '../../domain/usecases/patch_failure_usecases.dart';
import 'failed_updates_bloc.dart';
import 'instructions_panel_bloc.dart';
import 'widgets/repair_draft_panel.dart';

/// One outstanding failure per path (application, platform) with a repair draft waiting, and how
/// many failures that path has — most first, so the draft that fixes the most machines is on top.
///
/// One per path because a draft repairs the path's script, and signing it clears every host failing
/// on that script (`SignUpgradePathScriptCommandHandler`), so a second panel for the same path would
/// be the same draft twice.
List<({PatchFailure failure, int hosts})> repairDraftsByPath(List<PatchFailure> failures) {
  final byPath = <String, List<PatchFailure>>{};
  for (final failure in failures.where((f) => f.hasRepairDraft)) {
    byPath.putIfAbsent('${failure.applicationName}\u0000${failure.platform}', () => []).add(failure);
  }
  return [for (final group in byPath.values) (failure: group.first, hosts: group.length)]
    ..sort((a, b) => b.hosts != a.hosts
        ? b.hosts.compareTo(a.hosts)
        : a.failure.applicationName.toLowerCase().compareTo(b.failure.applicationName.toLowerCase()));
}

/// Every repair Kintsugi has drafted and nobody has signed, one per script, on one page.
///
/// Failed Updates lists a row per host, so one draft for a script failing on 281 machines read as
/// 281 things to approve when it was one signature. This shows each draft once, with one host's
/// output and the same [RepairDraftPanel] Failed Updates opens: the same diff, the same rule that
/// every change from a signed script is marked read first, and one Sign per draft. Nothing here signs
/// more than the draft its button sits under — signing is the only execution gate (`src/CLAUDE.md`).
class RepairDraftsScreen extends StatelessWidget {
  const RepairDraftsScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        // Failed Updates' own bloc: it already re-reads the list and words the notice after a signature.
        create: (_) => FailedUpdatesBloc(
          getFailures: locator<GetPatchFailures>(),
          dismissFailure: locator<DismissPatchFailure>(),
          reverifyFailures: locator<ReverifyPatchFailures>(),
        )..add(const FailedUpdatesRequested()),
        child: const BlocBuilder<FailedUpdatesBloc, FailedUpdatesState>(builder: _build),
      );

  static Widget _build(BuildContext context, FailedUpdatesState state) {
    final bloc = context.read<FailedUpdatesBloc>();
    final drafts = repairDraftsByPath(state.failures);

    return PageScaffold(
      title: 'Repair Drafts',
      children: [
        SectionHeader(
          title: 'Repairs Waiting For A Signature',
          hints: const [
            HintText(
              'One per script. Agents keep running the signed script until its repair is signed, and '
              'signing one clears every host failing on that script.',
            ),
          ],
          actions: [
            SecondaryButton(
              label: 'Reload',
              onPressed: () => bloc.add(const FailedUpdatesRequested(showSpinner: false)),
            ),
          ],
        ),
        Text(
          state.loading && state.failures.isEmpty
              ? 'Loading...'
              : '${drafts.length} waiting',
          style: Theme.of(context).textTheme.bodyMedium?.copyWith(color: context.palette.muted),
        ),
        const SizedBox(height: 12),
        if (state.error case final error? when error.isNotEmpty) AlertBox.error(error),
        if (state.notice case final notice? when notice.isNotEmpty)
          AlertBox.success(
            notice,
            child: state.noticeLinkUrl == null
                ? null
                : LinkText(
                    label: 'View pull request',
                    onTap: () => locator<PageNavigator>().go(state.noticeLinkUrl!),
                  ),
          ),
        if (state.loading && state.failures.isEmpty)
          const EmptyPanel('Loading repair drafts...')
        else if (drafts.isEmpty)
          const EmptyPanel('No repair is waiting for a signature.')
        else
          for (final draft in drafts) ...[
            _DraftSection(
              failure: draft.failure,
              hosts: draft.hosts,
              onSigned: (outcome) => bloc.add(FailedUpdateScriptSigned(draft.failure.id, outcome)),
            ),
            const SizedBox(height: 28),
          ],
      ],
    );
  }
}

/// One draft: which script, how far its failure reaches, what one host reported, then the panel.
class _DraftSection extends StatelessWidget {
  const _DraftSection({required this.failure, required this.hosts, required this.onSigned});

  final PatchFailure failure;
  final int hosts;
  final ValueChanged<SignedScriptOutcome> onSigned;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;

    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        SubHeading('${failure.displayName ?? failure.applicationName} (${failure.platform})'),
        if (failure.exploitedCves.isNotEmpty)
          HintText(
            'Signing it lets Kintsugi patch ${failure.exploitedCves.take(5).join(', ')}'
            '${failure.exploitedCves.length > 5 ? ' and ${failure.exploitedCves.length - 5} more' : ''}, '
            'which attackers are exploiting.',
          ),
        HintText(
          'Failing on $hosts host${hosts == 1 ? '' : 's'}. What ${failure.hostname} reported, '
          '${failure.failureCount} attempt${failure.failureCount == 1 ? '' : 's'}:',
        ),
        const SizedBox(height: 6),
        Container(
          width: double.infinity,
          constraints: const BoxConstraints(maxHeight: 180),
          padding: const EdgeInsets.all(14),
          decoration: BoxDecoration(
            color: palette.accentWash(0.04),
            border: Border.all(color: palette.border),
            borderRadius: BorderRadius.circular(4),
          ),
          // Text, not SelectableText: main.dart's SelectionArea already makes it selectable (web/CLAUDE.md).
          child: SingleChildScrollView(
            child: Text(failure.details, style: AppTheme.mono(color: palette.text, size: 12.5)),
          ),
        ),
        const SizedBox(height: 12),
        RepairDraftPanel(key: ValueKey('repair-draft-${failure.id}'), failureId: failure.id, onSigned: onSigned),
      ],
    );
  }
}
