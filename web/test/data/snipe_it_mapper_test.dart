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
        'notInSnipe': 1,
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
            'hostname': 'PC-0001',
            'serial': 'MONSER002',
            'assetId': null,
            'action': 'create',
            'kind': 'monitor',
            'changes': [
              {'field': 'Name', 'old': null, 'new': 'MON-MONSER002'},
            ],
          },
        ],
        'planTruncated': false,
        'notInSnipeHosts': [
          {'hostname': 'PC-NEW', 'serial': 'SERIAL0099', 'lastSeenUtc': '2026-12-10T04:30:00+00:00'},
        ],
        'statusCounts': {'Deployed': 5, 'Retired - Awaiting Certificate': 1},
        'statusHosts': [
          {'hostname': 'PC-OLD', 'serial': 'SERIAL0007', 'status': 'Retired - Awaiting Certificate', 'lastSeenUtc': null},
        ],
      },
    });

    expect(settings.hasToken, isTrue);
    expect(settings.fieldMap, {'ram': '_snipeit_memory_901'});
    expect(settings.facts.map((f) => f.key), ['ram', 'lastSynced']);
    expect(settings.laptopCategoryId, 12);
    final run = settings.lastRun!;
    expect(run.dryRun, isTrue);
    expect(run.breaker!.tripped, isTrue);
    expect((run.breaker!.creating, run.breaker!.hosts), (1, 3));
    expect(run.skipped.single.reason, contains('Ambiguous'));
    expect(run.plan.first.changes.single, const SnipeItFieldChange('RAM', '8 GB', '16 GB'));
    expect(run.plan.last.assetId, isNull);
    expect(run.plan.last.action, 'create');
    expect(run.notInSnipe, 1);
    expect(run.notInSnipeHosts.single,
        SnipeItNotInSnipe('PC-NEW', 'SERIAL0099', DateTime.utc(2026, 12, 10, 4, 30)));
    expect(run.statusCounts['Deployed'], 5);
    expect(run.statusHosts.single, const SnipeItHostStatus('PC-OLD', 'SERIAL0007', 'Retired - Awaiting Certificate', null));
  });

  test('a report from before IP-1138 reads as nobody not in Snipe-IT', () {
    final report = snipeItRunReportFromJson({'created': 3, 'matched': 2});
    expect(report.notInSnipe, 0);
    expect(report.notInSnipeHosts, isEmpty);
    expect(report.statusCounts, isEmpty);
    expect(report.statusHosts, isEmpty);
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
      'laptopCategoryId': 12,
      'desktopCategoryId': null,
      'tabletCategoryId': null,
      'fieldsetId': 3,
      'fieldMap': {'ram': '_snipeit_memory_901'},
      'tabletPatterns': ['Surface Pro'],
      'monitorCategoryId': null,
      'monitorFieldsetId': null,
      'monitorStatusId': null,
      'monitorTagPrefix': null,
      'monitorUserColumn': null,
      'officeNetworks': <Map<String, dynamic>>[],
    });
  });

  test('reads and writes the monitor settings and office networks (IP-1137)', () {
    final settings = snipeItSettingsFromJson({
      'monitorCategoryId': 40,
      'monitorFieldsetId': 41,
      'monitorStatusId': 42,
      'monitorTagPrefix': 'MON',
      'monitorUserColumn': '_snipeit_monitor_user_906',
      'officeNetworks': [
        {'network': '192.0.2.0/24', 'locationId': 71, 'locationName': 'Office A'},
        {'network': '198.51.100.0/24', 'locationId': 73, 'locationName': null},
        {'network': 'no location'},
      ],
      'officeAddressesSaved': true,
    });
    expect(settings.monitorCategoryId, 40);
    expect(settings.monitorTagPrefix, 'MON');
    expect(settings.officeNetworks, const [
      SnipeItOfficeNetwork('192.0.2.0/24', 71, 'Office A'),
      SnipeItOfficeNetwork('198.51.100.0/24', 73),
    ]);
    expect(settings.officeAddressesSaved, isTrue);
    expect(snipeItSettingsFromJson({}).officeAddressesSaved, isFalse);

    final json = snipeItSettingsUpdateToJson(const SnipeItSettingsUpdate(
      url: null,
      token: null,
      enabled: false,
      dryRun: true,
      laptopCategoryId: null,
      desktopCategoryId: null,
      tabletCategoryId: null,
      fieldsetId: null,
      fieldMap: {},
      tabletPatterns: [],
      monitorCategoryId: 40,
      monitorTagPrefix: 'MON',
      officeNetworks: [SnipeItOfficeNetwork('192.0.2.0/24', 71, 'Office A')],
    ));
    expect(json['monitorCategoryId'], 40);
    expect(json['monitorTagPrefix'], 'MON');
    expect(json['officeNetworks'], [
      {'network': '192.0.2.0/24', 'locationId': 71, 'locationName': 'Office A'},
    ]);
  });

  test('reads a run report monitor half, kinds and the paste answer', () {
    final report = snipeItRunReportFromJson({
      'skipped': [
        {'hostname': 'PC-0001', 'serial': 'MONSER001', 'reason': 'another category', 'kind': 'monitor'},
        {'hostname': 'PC-0002', 'serial': 'SERIAL0002', 'reason': 'placeholder'},
      ],
      'plan': [
        {'hostname': 'PC-0001', 'serial': 'MONSER002', 'action': 'create', 'kind': 'monitor', 'changes': []},
      ],
      'monitors': {'hostsInOffice': 3, 'monitors': 4, 'created': 1, 'checkedOut': 2, 'note': null},
    });
    expect(report.skipped.map((s) => s.isMonitor), [true, false]);
    expect(report.plan.single.isMonitor, isTrue);
    expect(report.monitors, const SnipeItMonitorSummary(hostsInOffice: 3, monitors: 4, created: 1, checkedOut: 2));
    expect(snipeItRunReportFromJson({}).monitors, isNull);

    final paste = snipeItOfficeNetworkPasteFromJson({
      'networks': [
        {'network': '192.0.2.0/24', 'locationId': 71, 'locationName': 'Office A'},
      ],
      'refused': [
        {'lineNumber': 3, 'line': '10.1 = 5', 'reason': 'not an IPv4 network'},
      ],
    });
    expect(paste.networks.single, const SnipeItOfficeNetwork('192.0.2.0/24', 71, 'Office A'));
    expect(paste.refused.single, const SnipeItRefusedLine(3, '10.1 = 5', 'not an IPv4 network'));
  });
}
