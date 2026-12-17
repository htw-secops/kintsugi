import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/software_mapper.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/software_title.dart';

/// The Software screen's DTOs, read the way `AdminSoftwareController` writes them: `SoftwareMode` and
/// `SoftwareScriptState` as **names**.
void main() {
  test('reads a title and a secret summary, with the enums as names', () {
    final overview = softwareOverviewFromJson({
      'titles': [
        {
          'id': 't1',
          'name': 'Greenshot',
          'platform': 'Windows',
          'packageManager': 'winget',
          'packageId': 'Greenshot.Greenshot',
          'detectAs': null,
          'mode': 'SelfService',
          'secretNames': ['EXAMPLE_KEY'],
          'assignedToAll': true,
          'assignedHostNames': ['host-a'],
          'compliantCount': 3,
          'pendingCount': 2,
          'failedCount': 1,
          'notApplicableCount': 4,
          'scriptState': 'NoActionMode',
        },
      ],
      'secrets': [
        {'name': 'EXAMPLE_KEY', 'hasValue': true, 'updatedBy': 'admin', 'updatedUtc': '2026-11-19T01:02:03+00:00'},
      ],
    });

    final title = overview.titles.single;
    expect(title.mode, SoftwareMode.selfService);
    expect(title.scriptState, SoftwareScriptState.noActionMode);
    expect(title.operatingSystem, 'Windows');
    expect(title.managerBucket, 'pm:winget');
    expect(title.isCustom, isFalse);
    expect(
      [title.compliantCount, title.pendingCount, title.failedCount, title.notApplicableCount],
      [3, 2, 1, 4],
    );

    final secret = overview.secrets.single;
    expect(secret.name, 'EXAMPLE_KEY');
    expect(secret.hasValue, isTrue);
    expect(secret.updatedUtc, isNotNull);
  });

  test('reads the hosts an all-hosts assignment leaves out, and none when an older server sends nothing', () {
    final exempt = softwareTitleFromJson({
      'id': 't',
      'name': 'x',
      'platform': 'Windows',
      'mode': 'Prohibited',
      'assignedToAll': true,
      'excludedHostNames': ['dev-1', 'dev-2'],
    });
    expect(exempt.excludedHostNames, ['dev-1', 'dev-2']);

    final older = softwareTitleFromJson({'id': 't', 'name': 'x', 'platform': 'Windows', 'mode': 'Prohibited'});
    expect(older.excludedHostNames, isEmpty);
  });

  test('a mode or script state this client does not know is null, never a guess', () {
    final title = softwareTitleFromJson({'id': 'x', 'name': 'x', 'platform': 'Linux', 'mode': 'Quarantined', 'scriptState': 2});

    expect(title.mode, isNull);
    expect(title.scriptState, isNull);
    expect(title.isCustom, isTrue);
    expect(title.operatingSystem, 'Linux');
  });

  test('waitForPrinters is read when sent, and false from a server that predates it', () {
    final waits = softwareTitleFromJson(
        {'id': 'x', 'name': 'x', 'platform': 'Windows', 'mode': 'Prohibited', 'scriptState': 'Ready', 'waitForPrinters': true});
    final older = softwareTitleFromJson({'id': 'x', 'name': 'x', 'platform': 'Windows', 'mode': 'Prohibited', 'scriptState': 'Ready'});

    expect(waits.waitForPrinters, isTrue);
    expect(older.waitForPrinters, isFalse);
  });

  test('a draft always sends waitForPrinters', () {
    const draft = SoftwareTitleDraft(name: 'x', platform: 'Windows', mode: SoftwareMode.prohibited, waitForPrinters: true);
    expect(draft.toJson()['waitForPrinters'], isTrue);
    expect(const SoftwareTitleDraft(name: 'x', platform: 'Windows', mode: SoftwareMode.required).toJson()['waitForPrinters'], isFalse);
  });

  test('waiting for printers is offered only on a Prohibited Windows title', () {
    expect(canWaitForPrinters(SoftwareMode.prohibited, 'Windows'), isTrue);
    expect(canWaitForPrinters(SoftwareMode.required, 'Windows'), isFalse);
    expect(canWaitForPrinters(SoftwareMode.selfService, 'Windows'), isFalse);
    expect(canWaitForPrinters(SoftwareMode.prohibited, 'macOS'), isFalse);
    expect(canWaitForPrinters(null, 'Windows'), isFalse);
  });

  test('every mode and script state round-trips through its wire name', () {
    for (final mode in SoftwareMode.values) {
      expect(softwareModeFromJson(mode.wireName), mode);
    }
    for (final state in SoftwareScriptState.values) {
      expect(softwareScriptStateFromJson(state.wireName), state);
    }
  });

  test('a draft sends the mode as a name, and a platform only for a custom title', () {
    const managed = SoftwareTitleDraft(
      name: 'Greenshot',
      packageManager: 'winget',
      platform: 'Windows',
      packageId: 'Greenshot.Greenshot',
      mode: SoftwareMode.prohibited,
    );
    const custom = SoftwareTitleDraft(name: 'Example App', platform: 'macOS', mode: SoftwareMode.required);

    expect(managed.toJson()['mode'], 'Prohibited');
    expect(managed.toJson()['platform'], isNull);
    expect(custom.toJson()['platform'], 'macOS');
    expect(custom.toJson()['packageManager'], isNull);
  });

  test('a run-now answer carries the counts, and the screen only when the server sent it', () {
    final bare = softwareRunNowResultFromJson({'requested': 2, 'notRequested': ['host-b']});
    final full = softwareRunNowResultFromJson({'requested': 0, 'notRequested': [], 'titles': [], 'secrets': []});

    expect(bare.result.requested, 2);
    expect(bare.result.notRequested, ['host-b']);
    expect(bare.overview, isNull);
    expect(full.overview, isNotNull);
  });

  test('a secret summary never picks up a value, even if one were sent', () {
    final secret = scriptSecretSummaryFromJson({'name': 'EXAMPLE_KEY', 'hasValue': true, 'value': 'should-not-appear'});

    expect(secret.toString(), isNot(contains('should-not-appear')));
    expect(secret.props, isNot(contains('should-not-appear')));
  });

  group('the Prohibit DTOs (IP-1265)', () {
    test('reads an option from a package manager, scriptState by name', () {
      final option = prohibitOptionFromJson({
        'operatingSystem': 'Windows',
        'hostCount': 374,
        'source': 'packageManager',
        'packageManager': 'winget',
        'packageId': 'Example.Assistant',
        'coveredHostCount': 336,
        'outsideHostCount': 38,
        'scriptState': 'NoActionMode',
        'existingTitleId': '11111111-1111-1111-1111-111111111111',
      });

      expect(option.viaPackageManager, isTrue);
      expect((option.packageManager, option.packageId), ('winget', 'Example.Assistant'));
      expect((option.hostCount, option.coveredHostCount, option.outsideHostCount), (374, 336, 38));
      expect(option.scriptState, SoftwareScriptState.noActionMode);
      expect(option.existingTitleId, '11111111-1111-1111-1111-111111111111');
    });

    test('a custom option has no manager or id, and no existing title', () {
      final option = prohibitOptionFromJson({
        'operatingSystem': 'macOS',
        'hostCount': 2,
        'source': 'custom',
        'packageManager': null,
        'packageId': null,
        'coveredHostCount': 2,
        'outsideHostCount': 0,
        'scriptState': 'Missing',
        'existingTitleId': null,
      });

      expect(option.viaPackageManager, isFalse);
      expect((option.packageManager, option.packageId, option.existingTitleId), (null, null, null));
      expect(option.scriptState, SoftwareScriptState.missing);
    });

    test('a scriptState this client does not know reads as null, never as Ready', () {
      final option = prohibitOptionFromJson({'operatingSystem': 'Linux', 'source': 'custom', 'scriptState': 'Quarantined'});

      expect(option.scriptState, isNull);
    });

    test('reads a preview with its options, and a refusal with none', () {
      final allowed = prohibitPreviewFromJson({
        'applicationName': 'Example',
        'refusal': null,
        'options': [
          {'operatingSystem': 'Windows', 'hostCount': 1, 'source': 'custom', 'scriptState': 'Ready'},
        ],
      });
      final refused = prohibitPreviewFromJson({'applicationName': 'Kintsugi Patching Agent', 'refusal': 'Kintsugi cannot remove itself.', 'options': []});

      expect(allowed.refusal, isNull);
      expect(allowed.options.single.scriptState, SoftwareScriptState.ready);
      expect(refused.refusal, 'Kintsugi cannot remove itself.');
      expect(refused.options, isEmpty);
    });
  });
}
