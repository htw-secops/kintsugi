import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/host_mapper.dart';
import 'package:kintsugi_web/domain/entities/host.dart';

/// `HostDto.diskEncryption` and `HostDto.asset` as the Hosts screen reads them. Hand-mirrored (see
/// `.claude/rules/hand-mirrored-dtos.md`); placeholders only.
void main() {
  test('reads every asset field the register sends', () {
    final host = hostFromJson({
      'id': 'a',
      'diskEncryption': 'Suspended',
      'asset': {
        'assetTag': 'A-01234',
        'status': 'In Use',
        'statusSince': '2026-10-14',
        'site': 'North',
        'office': 'North Central',
        'officeLeaderShortName': 'Sam E.',
        'deviceType': 'Admin Laptop',
        'refreshDue': '2030-10-14',
        'warrantyEnd': '2029-10-14',
        'checks': [
          {'key': 'wrong_holder', 'label': 'In use, but signed in by someone else', 'tag': 'Wrong holder'},
        ],
        'workflows': [
          {'kind': 'claim', 'state': 'Waiting for approval', 'since': '2026-11-28', 'url': 'https://register.example.com/w/1'},
        ],
        'assetUrl': 'https://assets.example.com/hardware/7',
        'registerUrl': 'https://register.example.com/d/A-01234',
        'receivedAtUtc': '2026-12-01T00:40:00+00:00',
      },
    });

    // Lower-cased so the panel compares one spelling.
    expect(host.diskEncryption, 'suspended');
    final asset = host.asset!;
    expect(asset.assetTag, 'A-01234');
    expect(asset.status, 'In Use');
    // A date, at local midnight, never shifted a day by the browser's offset.
    expect(asset.statusSince, DateTime(2026, 10, 14));
    expect(asset.site, 'North');
    expect(asset.office, 'North Central');
    expect(asset.officeLeaderShortName, 'Sam E.');
    expect(asset.deviceType, 'Admin Laptop');
    expect(asset.refreshDue, DateTime(2030, 10, 14));
    expect(asset.warrantyEnd, DateTime(2029, 10, 14));
    expect(asset.checks, const [
      AssetCheck(key: 'wrong_holder', label: 'In use, but signed in by someone else', tag: 'Wrong holder'),
    ]);
    expect(asset.workflows, [
      AssetWorkflow(
        kind: 'claim',
        state: 'Waiting for approval',
        since: DateTime(2026, 11, 28),
        url: 'https://register.example.com/w/1',
      ),
    ]);
    expect(asset.assetUrl, 'https://assets.example.com/hardware/7');
    expect(asset.registerUrl, 'https://register.example.com/d/A-01234');
    expect(asset.receivedAtUtc!.toUtc(), DateTime.utc(2026, 12, 1, 0, 40));
  });

  test('an older server, and a host the register does not list, have no asset and no encryption', () {
    final older = hostFromJson({'id': 'a'});
    final unlisted = hostFromJson({'id': 'a', 'diskEncryption': null, 'asset': null});

    expect(older.asset, isNull);
    expect(older.diskEncryption, isNull);
    expect(unlisted.asset, isNull);
    expect(unlisted.diskEncryption, isNull);
  });

  test('an asset with every field null or absent reads as empty, not as a failure', () {
    final nulls = hostFromJson({
      'id': 'a',
      'asset': {
        'assetTag': null,
        'status': '',
        'statusSince': null,
        'site': null,
        'checks': null,
        'workflows': null,
        'assetUrl': null,
        'registerUrl': null,
        'receivedAtUtc': null,
      },
    }).asset!;
    final empty = hostFromJson({'id': 'a', 'asset': <String, dynamic>{}}).asset!;

    for (final asset in [nulls, empty]) {
      expect(asset, const HostAsset());
      expect(asset.checks, isEmpty);
      expect(asset.workflows, isEmpty);
    }
  });

  test('a link that is not https is dropped, and a bad date is null', () {
    final asset = hostFromJson({
      'id': 'a',
      'asset': {
        'assetUrl': 'javascript:alert(1)',
        'registerUrl': 'http://register.example.com/d/1',
        'refreshDue': 'soon',
        'workflows': [
          {'kind': 'return', 'state': null, 'since': null, 'url': 'ftp://register.example.com/w/2'},
          // No kind: nothing to say what it is, so it is not shown.
          {'state': 'Open'},
        ],
        'checks': [
          // No tag: nothing to draw.
          {'key': 'x', 'label': 'Something'},
          // No label: the tag is all there is, so it is the text too.
          {'key': 'y', 'tag': 'Lost'},
        ],
      },
    }).asset!;

    expect(asset.assetUrl, isNull);
    expect(asset.registerUrl, isNull);
    expect(asset.refreshDue, isNull);
    expect(asset.workflows, const [AssetWorkflow(kind: 'return')]);
    expect(asset.checks, const [AssetCheck(key: 'y', label: 'Lost', tag: 'Lost')]);
  });
}
