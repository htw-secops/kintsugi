import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:go_router/go_router.dart';
import 'package:intl/intl.dart';

import '../../core/router/app_router.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../domain/entities/whats_new.dart';
import 'whats_new_cubit.dart';

/// Every update, newest first, a panel per day. Reached from the version under the sidebar's logo.
class WhatsNewScreen extends StatefulWidget {
  const WhatsNewScreen({super.key});

  @override
  State<WhatsNewScreen> createState() => _WhatsNewScreenState();
}

class _WhatsNewScreenState extends State<WhatsNewScreen> {
  @override
  void initState() {
    super.initState();
    // Opening the page counts as seeing it, so the popup does not repeat it on the next page.
    context.read<WhatsNewCubit>().markSeen();
  }

  @override
  Widget build(BuildContext context) => BlocConsumer<WhatsNewCubit, WhatsNewState>(
        // The entries can arrive after the page opened, on a first load straight to /whats-new.
        listenWhen: (_, current) => current.unseen.isNotEmpty,
        listener: (context, _) => context.read<WhatsNewCubit>().markSeen(),
        builder: (context, state) => PageScaffold(
          title: "What's new",
          subtitle: 'What each update to the Kintsugi server and this admin UI changed, newest first. '
              'What changed in each agent build is listed under its row on the Clients screen.',
          children: [
            if (state.updates.isEmpty) const EmptyPanel('Nothing has been listed yet.'),
            for (final MapEntry(key: day, value: changes) in whatsNewByDay(state.updates).entries)
              Padding(
                padding: const EdgeInsets.only(bottom: 16),
                child: KintsugiPanel(
                  padding: const EdgeInsets.all(20),
                  child: WhatsNewDay(day: day, changes: changes),
                ),
              ),
          ],
        ),
      );
}

/// Shows the popup the first time the app loads with entries this browser has not seen. Wraps the
/// shell's page, below the [WhatsNewCubit] the shell provides.
class WhatsNewPopup extends StatelessWidget {
  const WhatsNewPopup({super.key, required this.onWhatsNewPage, required this.child});

  /// The page marks them seen itself; a popup over it would list what is already on screen.
  final bool onWhatsNewPage;

  final Widget child;

  @override
  Widget build(BuildContext context) => BlocListener<WhatsNewCubit, WhatsNewState>(
        listenWhen: (previous, current) => previous.unseen.isEmpty && current.unseen.isNotEmpty,
        listener: (context, state) {
          if (!onWhatsNewPage) _show(context, state.unseen);
        },
        child: child,
      );

  static Future<void> _show(BuildContext context, List<WhatsNewUpdate> unseen) async {
    final cubit = context.read<WhatsNewCubit>();
    final days = whatsNewByDay(unseen);
    final seeAll = await showDialog<bool>(
      context: context,
      builder: (dialogContext) => AlertDialog(
        backgroundColor: dialogContext.palette.surface,
        shape: RoundedRectangleBorder(
          borderRadius: BorderRadius.circular(6),
          side: BorderSide(color: dialogContext.palette.border),
        ),
        title: Text(
          days.length == 1 ? "What's new" : "What's new since you last looked",
          style: Theme.of(dialogContext).textTheme.titleLarge,
        ),
        content: SizedBox(
          width: 640,
          child: SingleChildScrollView(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              mainAxisSize: MainAxisSize.min,
              children: [
                for (final MapEntry(key: day, value: changes) in days.entries)
                  Padding(
                    padding: const EdgeInsets.only(bottom: 20),
                    child: WhatsNewDay(day: day, changes: changes),
                  ),
              ],
            ),
          ),
        ),
        actions: [
          SecondaryButton(label: 'See every update', onPressed: () => Navigator.of(dialogContext).pop(true)),
          PrimaryButton(label: 'Got it', onPressed: () => Navigator.of(dialogContext).pop(false)),
        ],
      ),
    );
    // However it was closed — a button, Escape or a click outside — it has been seen.
    await cubit.markSeen();
    if (seeAll == true && context.mounted) context.go(Routes.whatsNew);
  }
}

/// [updates] by day, newest first, each day's changes in the order their files sort.
Map<DateTime, List<WhatsNewChange>> whatsNewByDay(List<WhatsNewUpdate> updates) {
  final days = <DateTime, List<WhatsNewChange>>{};
  for (final update in updates) {
    (days[update.date] ??= []).addAll(update.changes);
  }
  return days;
}

/// One day's changes: the date, then a line per change with its kind's badge.
class WhatsNewDay extends StatelessWidget {
  const WhatsNewDay({super.key, required this.day, required this.changes});

  final DateTime day;
  final List<WhatsNewChange> changes;

  static final _date = DateFormat('d MMMM y');

  @override
  Widget build(BuildContext context) {
    // Every badge in a slot as wide as the widest, so the text after them starts on one line.
    final badgeWidth = StatusChip.widthFor(context, WhatsNewKind.improved.label);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Text(_date.format(day), style: Theme.of(context).textTheme.titleMedium),
        for (final change in changes)
          Padding(
            padding: const EdgeInsets.only(top: 10),
            child: Row(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                SizedBox(
                  width: badgeWidth,
                  child: Align(
                    alignment: Alignment.centerLeft,
                    child: StatusChip(change.kind.label, statusKey: 'whats-new-${change.kind.name}'),
                  ),
                ),
                const SizedBox(width: 12),
                Expanded(child: Text(change.text)),
              ],
            ),
          ),
      ],
    );
  }
}
