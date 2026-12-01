import 'package:equatable/equatable.dart';

/// What sort of change a What's new line is, shown as the badge beside it. `new`, `improved` or
/// `fixed` in an entry file — see `web/assets/whats_new/` and web/CLAUDE.md.
enum WhatsNewKind {
  added('New'),
  improved('Improved'),
  fixed('Fixed');

  const WhatsNewKind(this.label);

  final String label;
}

/// One change, in the words an administrator uses: what they will notice, never which file changed.
class WhatsNewChange extends Equatable {
  const WhatsNewChange(this.kind, this.text);

  final WhatsNewKind kind;
  final String text;

  @override
  List<Object?> get props => [kind, text];
}

/// One entry file: what one pull request changed.
///
/// Dated by its file name rather than numbered, because the server's version is stamped at image
/// build time from the commit count (root CLAUDE.md, Conventions), so an entry cannot know the
/// number it will ship under when it is written.
class WhatsNewUpdate extends Equatable {
  const WhatsNewUpdate({required this.id, required this.date, required this.changes});

  /// The file name without `.json`, `YYYY-MM-DD-<slug>`. Unique, and what a browser remembers as
  /// seen — not the date, because a pull request written on Monday can merge after one written on
  /// Tuesday that this browser has already been shown.
  final String id;

  final DateTime date;
  final List<WhatsNewChange> changes;

  @override
  List<Object?> get props => [id, date, changes];
}
