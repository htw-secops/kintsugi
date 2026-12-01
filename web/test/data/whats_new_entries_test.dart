import 'dart:io';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/repositories/whats_new_repository_impl.dart';

/// Every What's new entry is well formed, and every one is in the bundle.
///
/// The ATS's tests/test_changelog.py, ported. A misnamed file is skipped by the asset filter rather
/// than failing, and a malformed one empties the page in production, so this is where both fail.
void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  final files = Directory('assets/whats_new').listSync().whereType<File>().toList();

  test('every file is named YYYY-MM-DD-<slug>.json and parses', () {
    expect(files, isNotEmpty);
    for (final file in files) {
      final path = 'assets/whats_new/${file.uri.pathSegments.last}';
      final match = WhatsNewRepositoryImpl.name.firstMatch(path);
      expect(match, isNotNull, reason: '$path: name it like 2026-12-01-what-changed.json (lower case, digits and dashes)');
      final update = WhatsNewRepositoryImpl.parse(match!.group(1)!, file.readAsStringSync());
      expect(update.date.toIso8601String().substring(0, 10), match.group(2), reason: '$path: not a real date');
    }
  });

  test('the bundle lists every file, newest first', () async {
    final updates = await WhatsNewRepositoryImpl(rootBundle).updates();
    expect(updates, hasLength(files.length));
    final ids = updates.map((u) => u.id).toList();
    expect(ids, [...ids]..sort((a, b) => b.compareTo(a)));
  });

  test('parse refuses an unknown kind and an empty entry', () {
    expect(() => WhatsNewRepositoryImpl.parse('2026-12-01-x', '{"changes": [{"kind": "added", "text": "x"}]}'),
        throwsFormatException);
    expect(() => WhatsNewRepositoryImpl.parse('2026-12-01-x', '{"changes": []}'), throwsFormatException);
    expect(() => WhatsNewRepositoryImpl.parse('2026-12-01-x', '{"changes": [{"kind": "new", "text": " "}]}'),
        throwsFormatException);
  });
}
