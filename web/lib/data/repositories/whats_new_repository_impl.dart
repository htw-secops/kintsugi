import 'dart:convert';

import 'package:flutter/services.dart';

import '../../domain/entities/whats_new.dart';
import '../../domain/repositories/repositories.dart';

/// Reads What's new from the bundle: one JSON file per pull request under `web/assets/whats_new/`.
///
/// Not from the API, because nothing about it is the server's to decide: the entries ship in the
/// same image as the change they describe, and a file per pull request, found through the asset
/// manifest, means two open pull requests never edit the same line. One list everybody adds to the
/// top of would conflict the way the hand-bumped `<Version>` did (root CLAUDE.md, Conventions).
class WhatsNewRepositoryImpl implements WhatsNewRepository {
  const WhatsNewRepositoryImpl([this._bundle]);

  /// Null for the app's own bundle. A test passes [rootBundle] too, which holds the real entries.
  final AssetBundle? _bundle;

  /// `assets/whats_new/2026-12-01-whats-new.json`: the date, then a slug. A file that does not match
  /// is not listed, and `test/data/whats_new_entries_test.dart` fails it rather than let it vanish.
  static final name = RegExp(r'^assets/whats_new/((\d{4}-\d{2}-\d{2})-[a-z0-9-]+)\.json$');

  @override
  Future<List<WhatsNewUpdate>> updates() async {
    final bundle = _bundle ?? rootBundle;
    final manifest = await AssetManifest.loadFromAssetBundle(bundle);
    final updates = <WhatsNewUpdate>[];
    for (final path in manifest.listAssets()) {
      final match = name.firstMatch(path);
      if (match != null) updates.add(parse(match.group(1)!, await bundle.loadString(path)));
    }
    updates.sort((a, b) => b.id.compareTo(a.id));
    return updates;
  }

  /// One entry file's contents: `{"changes": [{"kind": "new", "text": "..."}]}`.
  static WhatsNewUpdate parse(String id, String source) {
    final json = jsonDecode(source) as Map<String, dynamic>;
    final changes = [
      for (final change in json['changes'] as List<dynamic>)
        WhatsNewChange(
          switch ((change as Map<String, dynamic>)['kind']) {
            'new' => WhatsNewKind.added,
            'improved' => WhatsNewKind.improved,
            'fixed' => WhatsNewKind.fixed,
            final other => throw FormatException('$id: kind must be new, improved or fixed, not $other'),
          },
          change['text'] as String,
        ),
    ];
    if (changes.isEmpty || changes.any((c) => c.text.trim().isEmpty)) {
      throw FormatException('$id: needs at least one change, each with some text');
    }
    return WhatsNewUpdate(id: id, date: DateTime.parse(id.substring(0, 10)), changes: changes);
  }
}
