import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/autonomy_mapper.dart';
import 'package:kintsugi_web/data/models/host_mapper.dart';

/// `HostDto.crowdStrike`, `crowdStrikeReason` and `snipe`, and `CoverageDto` (IP-1320), as the admin UI reads them. Hand-mirrored
/// (see `.claude/rules/hand-mirrored-dtos.md`); placeholders only.
void main() {
  test('reads the CrowdStrike word, its reason and the Snipe-IT status of a host', () {
    final host = hostFromJson({
      'id': 'a',
      'crowdStrike': 'notSeen',
      'crowdStrikeReason': 'On the device: running (7.18). In CrowdStrike: last seen 9 days ago, normal.',
      'snipe': {
        'state': 'matched',
        'statusName': 'Ready to Deploy',
        'statusType': 'deployable',
        'assetTag': 'TAG-1',
        'modelName': 'Model 1',
        'link': 'https://snipe.example.com/hardware/1',
        'archived': false,
        'checkedOut': true,
        'pulledUtc': '2026-12-22T01:00:00+00:00',
      },
    });

    expect(host.crowdStrike, 'notSeen');
    expect(host.crowdStrikeReason, contains('last seen 9 days ago'));
    final snipe = host.snipe!;
    expect((snipe.state, snipe.statusName, snipe.statusType, snipe.assetTag), ('matched', 'Ready to Deploy', 'deployable', 'TAG-1'));
    expect(snipe.link, 'https://snipe.example.com/hardware/1');
    expect(snipe.checkedOut, isTrue);
    expect(snipe.pulledUtc!.toUtc(), DateTime.utc(2026, 12, 22, 1));
  });

  test('reads HostDto.membership, and an older server reads as in use (IP-1343)', () {
    expect(hostFromJson({'id': 'a', 'membership': 'stockRetiring'}).isRetiringStock, isTrue);
    expect(hostFromJson({'id': 'a', 'membership': 'stockReady'}).isRetiringStock, isFalse);
    expect(hostFromJson({'id': 'a'}).membership, 'inUse');
  });

  test('reads the sixth Coverage list, and the Autonomy stock row (IP-1343)', () {
    final c = fleetCoverageFromJson({
      'crowdStrikeAvailable': true,
      'onlineInCrowdStrikeSilentInKintsugi': {
        'count': 1,
        'truncated': false,
        'items': [
          {'hostId': 'h', 'hostname': 'PC-0004', 'serial': 'SERIAL0004', 'word': 'deadAgent', 'reason': 'why'},
        ],
      },
    });
    expect(c.onlineInCrowdStrikeSilentInKintsugi.items.single.word, 'deadAgent');
    expect(fleetCoverageFromJson(const {}).onlineInCrowdStrikeSilentInKintsugi.count, 0);
  });

  test('an older server sends none of them, which reads as null, never as a problem', () {
    final host = hostFromJson({'id': 'a'});
    expect(host.crowdStrike, isNull);
    expect(host.crowdStrikeReason, isNull);
    expect(host.snipe, isNull);
  });

  test('a Snipe-IT state with nothing else is a host Snipe-IT does not have', () {
    final snipe = hostSnipeFromJson({'state': 'notInSnipe'});
    expect(snipe.state, 'notInSnipe');
    expect(snipe.statusName, isNull);
    expect(snipe.link, isNull);
  });

  test('reads the five lists, and a list left out reads as empty', () {
    final c = fleetCoverageFromJson({
      'crowdStrikeAvailable': true,
      'crowdStrikePulledUtc': '2026-12-22T01:00:00+00:00',
      'snipePulledUtc': '2026-12-22T02:00:00+00:00',
      'inCrowdStrikeNotKintsugi': {
        'count': 1200,
        'truncated': true,
        'items': [
          {'hostname': 'ghost-1', 'serial': 'GHOST0001', 'platform': 'Windows', 'productType': 'Server', 'lastSeenUtc': '2026-12-21T00:00:00+00:00', 'agentVersion': '7.18'},
        ],
      },
      'notInSnipe': {
        'count': 1,
        'truncated': false,
        'items': [
          {'hostId': 'h1', 'hostname': 'PC-0001', 'serial': 'SERIAL0001', 'platform': 'Windows', 'reason': 'No asset with this serial in Snipe-IT.'},
        ],
      },
      'retiredButOnline': {
        'count': 1,
        'truncated': false,
        'items': [
          {'hostId': 'h2', 'hostname': 'PC-0002', 'serial': 'SERIAL0002', 'snipeStatus': 'Retired', 'assetTag': 'TAG-2', 'link': 'https://snipe.example.com/hardware/2'},
        ],
      },
      'deployedNotInKintsugi': {
        'count': 1,
        'truncated': false,
        'items': [
          {'assetTag': 'TAG-3', 'serial': 'GHOST0003', 'model': 'Model 3', 'status': 'Ready to Deploy', 'link': 'https://snipe.example.com/hardware/3', 'reason': 'Serial missing or a placeholder in Snipe-IT'},
        ],
      },
    });

    expect(c.crowdStrikeAvailable, isTrue);
    expect(c.snipeAvailable, isTrue);
    expect((c.inCrowdStrikeNotKintsugi.count, c.inCrowdStrikeNotKintsugi.truncated, c.inCrowdStrikeNotKintsugi.items.single.hostname), (1200, true, 'ghost-1'));
    expect(c.inKintsugiNotCrowdStrike.count, 0);
    expect(c.notInSnipe.items.single.reason, contains('No asset'));
    expect(c.retiredButOnline.items.single.snipeStatus, 'Retired');
    expect(c.deployedNotInKintsugi.items.single.assetTag, 'TAG-3');
    expect(c.deployedNotInKintsugi.items.single.reason, 'Serial missing or a placeholder in Snipe-IT');
  });

  test('an empty answer is unavailable on both sides', () {
    final c = fleetCoverageFromJson(const {});
    expect(c.crowdStrikeAvailable, isFalse);
    expect(c.snipeAvailable, isFalse);
  });
}
