import 'package:equatable/equatable.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:shared_preferences/shared_preferences.dart';

import '../../domain/entities/whats_new.dart';
import '../../domain/usecases/whats_new_usecases.dart';

class WhatsNewState extends Equatable {
  const WhatsNewState({this.updates = const [], this.unseen = const []});

  /// Every entry, newest first: the What's new page.
  final List<WhatsNewUpdate> updates;

  /// The entries this browser has not been shown: the popup. Empty once they have been.
  final List<WhatsNewUpdate> unseen;

  @override
  List<Object?> get props => [updates, unseen];
}

/// What's new, and which of it this browser has seen — the ATS's popup (IP-779), ported.
///
/// Seen is per browser, in `localStorage`, as the theme is: nothing is stored on the server, so a
/// second computer shows the popup once too. Read once per page load, so an update deployed while
/// the tab is open pops up on the next load, not mid-task.
class WhatsNewCubit extends Cubit<WhatsNewState> {
  WhatsNewCubit(GetWhatsNew getWhatsNew, this._preferences) : super(const WhatsNewState()) {
    _load(getWhatsNew);
  }

  /// The ids of every entry this browser had when it last closed the popup or opened the page.
  static const storageKey = 'kintsugi-whats-new-seen';

  final SharedPreferences _preferences;

  Future<void> _load(GetWhatsNew getWhatsNew) async {
    try {
      final updates = await getWhatsNew();
      if (!isClosed) emit(WhatsNewState(updates: updates, unseen: _unseen(updates)));
    } catch (_) {
      // A broken entry costs the popup and the page, never the app. test/data/whats_new_entries_test.dart
      // is what keeps one from merging.
    }
  }

  List<WhatsNewUpdate> _unseen(List<WhatsNewUpdate> updates) {
    final seen = _preferences.getStringList(storageKey);
    if (seen == null) {
      // A browser that has never been shown What's new gets the latest day, not the whole history.
      return [for (final update in updates) if (update.date == updates.first.date) update];
    }
    return [for (final update in updates) if (!seen.contains(update.id)) update];
  }

  /// Closing the popup, or opening the page, counts as having seen everything listed.
  Future<void> markSeen() async {
    if (state.unseen.isEmpty) return;
    emit(WhatsNewState(updates: state.updates));
    await _preferences.setStringList(storageKey, [for (final update in state.updates) update.id]);
  }
}
