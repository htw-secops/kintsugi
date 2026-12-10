import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/snipe_it_mapper.dart';
import 'package:kintsugi_web/domain/entities/snipe_it.dart';

/// Pins Settings > Snipe-IT's wire shapes against `SnipeItSettingsDto`, `SnipeItRunReport`, `SnipeItOptionsDto` and
/// `UpdateSnipeItSettingsCommand` (IP-1136). Nothing in CI compares the two sides. Every value is made up.
void main() {
  test('reads the settings, the facts and the last run with its plan, never a token', () {
    final settings = snipeItSettingsFromJson({
      'url': 'https://snipe.example.com',
      'hasToken': true,
      'isConnected': true,
      'enabled': true,
      'dryRun': true,
      'allowNextRun': false,
      'autoIncrementTags': false,
      'newAssetStatusId': 2,
      'laptopCategoryId': 12,
      'desktopCategoryId': 13,
      'tabletCategoryId': 17,
      'fieldsetId': 3,
      'fieldMap': {'ram': '_snipeit_memory_901'},
      'tabletPatterns': ['Surface Pro'],
      'facts': [
        {'key': 'ram', 'label': 'RAM'},
        {'key': 'lastSynced', 'label': 'Last synced'},
      ],
      'lastRunUtc': '2026-12-10T05:00:00+00:00',
      'lastRun': {
        'atUtc': '2026-12-10T05:00:00+00:00',
        'dryRun': true,
        'succeeded': true,
        'error': null,
        'hosts': 3,
        'matched': 2,
        'created': 1,
        'updated': 1,
        'unchanged': 1,
        'failed': 0,
        'breaker': {
          'changed': 1,
          'matched': 2,
          'limitPercent': 10,
          'tripped': true,
          'overridden': false,
          'creating': 1,
          'hosts': 3,
        },
        'skipped': [
          {'hostname': 'PC-0003', 'serial': 'SERIAL0003', 'reason': 'Ambiguous: 2 Snipe-IT assets hold this serial.'},
        ],
        'failures': <String>[],
        'warnings': ['PC-0001: model left as it is.'],
        'plan': [
          {
            'hostname': 'PC-0001',
            'serial': 'SERIAL0001',
            'assetId': 101,
            'action': 'update',
            'changes': [
              {'field': 'RAM', 'old': '8 GB', 'new': '16 GB'},
            ],
          },
          {
            'hostname': 'PC-NEW',
            'serial': 'SERIAL0099',
            'assetId': null,
            'action': 'create',
            'changes': [
              {'field': 'Name', 'old': null, 'new': 'PC-NEW'},
            ],
          },
        ],
        'planTruncated': false,
      },
    });

    expect(settings.hasToken, isTrue);
    expect(settings.fieldMap, {'ram': '_snipeit_memory_901'});
    expect(settings.facts.map((f) => f.key), ['ram', 'lastSynced']);
    expect(settings.newAssetStatusId, 2);
    final run = settings.lastRun!;
    expect(run.dryRun, isTrue);
    expect(run.breaker!.tripped, isTrue);
    expect((run.breaker!.creating, run.breaker!.hosts), (1, 3));
    expect(run.skipped.single.reason, contains('Ambiguous'));
    expect(run.plan.first.changes.single, const SnipeItFieldChange('RAM', '8 GB', '16 GB'));
    expect(run.plan.last.assetId, isNull);
    expect(run.plan.last.action, 'create');
  });

  test('an older server, or nothing saved, reads as off and in dry run', () {
    final settings = snipeItSettingsFromJson(const {});
    expect(settings.enabled, isFalse);
    expect(settings.dryRun, isTrue);
    expect(settings.fieldMap, isEmpty);
    expect(settings.lastRun, isNull);
  });

  test('reads the pickers by db_column_name', () {
    final options = snipeItOptionsFromJson({
      'fields': [
        {'id': 901, 'name': 'Memory / RAM', 'dbColumnName': '_snipeit_memory_901'},
      ],
      'statusLabels': [
        {'id': 2, 'name': 'Deployed'},
      ],
      'categories': [
        {'id': 12, 'name': 'Laptops'},
      ],
      'fieldsets': [
        {'id': 3, 'name': 'Computers'},
      ],
    });
    expect(options.fields.single.dbColumnName, '_snipeit_memory_901');
    expect(options.statusLabels.single, const SnipeItChoice(2, 'Deployed'));
  });

  test('writes the update as UpdateSnipeItSettingsCommand reads it; a blank token is null', () {
    const update = SnipeItSettingsUpdate(
      url: 'https://snipe.example.com',
      token: null,
      enabled: true,
      dryRun: true,
      autoIncrementTags: false,
      newAssetStatusId: 2,
      laptopCategoryId: 12,
      desktopCategoryId: null,
      tabletCategoryId: null,
      fieldsetId: 3,
      fieldMap: {'ram': '_snipeit_memory_901'},
      tabletPatterns: ['Surface Pro'],
    );
    expect(snipeItSettingsUpdateToJson(update), {
      'url': 'https://snipe.example.com',
      'token': null,
      'enabled': true,
      'dryRun': true,
      'autoIncrementTags': false,
      'newAssetStatusId': 2,
      'laptopCategoryId': 12,
      'desktopCategoryId': null,
      'tabletCategoryId': null,
      'fieldsetId': 3,
      'fieldMap': {'ram': '_snipeit_memory_901'},
      'tabletPatterns': ['Surface Pro'],
    });
  });
}
