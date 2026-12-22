import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/bitlocker_key_mapper.dart';
import 'package:kintsugi_web/data/models/host_activity_mapper.dart';
import 'package:kintsugi_web/data/models/host_mapper.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/domain/entities/host_activity.dart';

/// Pins the hand-mirrored `BitLockerKeyDto` and the escrow signal (IP-1158). Made-up IDs only.
void main() {
  test('reads BitLockerKeyDto, and the short ID is what the recovery screen shows', () {
    final key = bitLockerKeyFromJson({
      'id': 'k1',
      'hostId': null,
      'hostname': 'pc-1',
      'serialNumber': 'SERIAL-1',
      'mountPoint': 'C:',
      'protectorId': '{11111111-2222-3333-4444-555555555555}',
      'firstEscrowedUtc': '2026-12-01T00:00:00+00:00',
      'lastSeenUtc': '2026-12-11T00:00:00+00:00',
      'current': false,
      'supersededUtc': '2026-12-05T00:00:00+00:00',
      'hostRemoved': true,
      'lastRevealedUtc': null,
      'lastRevealedBy': null,
    });
    expect(key.hostId, isNull);
    expect(key.hostRemoved, isTrue);
    expect(key.current, isFalse);
    expect(key.shortId, '11111111');
    expect(key.rotationPending, isFalse, reason: 'absent is no rotation asked for');
  });

  test('reads rotationPending', () {
    final key = bitLockerKeyFromJson({
      'id': 'k',
      'protectorId': '{x}',
      'firstEscrowedUtc': '2026-12-01T00:00:00Z',
      'lastSeenUtc': '2026-12-01T00:00:00Z',
      'current': true,
      'rotationPending': true,
    });
    expect(key.rotationPending, isTrue);
  });

  test('an absent current flag reads as superseded, never as a held key', () {
    final key = bitLockerKeyFromJson({'id': 'k', 'protectorId': '{x}', 'firstEscrowedUtc': '2026-12-01T00:00:00Z', 'lastSeenUtc': '2026-12-01T00:00:00Z'});
    expect(key.current, isFalse);
  });

  test('reads the escrow signal on the host list and the host page, and an unknown word as no signal', () {
    Map<String, dynamic> host(Object? escrow) =>
        {'id': 'h', 'hostname': 'pc', 'serialNumber': 's', 'status': 0, 'appUpdatesAvailableCount': 0, 'recoveryKeyEscrow': escrow};
    expect(hostFromJson(host('missing')).recoveryKeyEscrow, RecoveryKeyEscrow.missing);
    expect(hostFromJson(host('escrowed')).recoveryKeyEscrow, RecoveryKeyEscrow.escrowed);
    expect(hostFromJson(host('later')).recoveryKeyEscrow, isNull);
    expect(hostFromJson(host(null)).recoveryKeyEscrow, isNull);

    expect(hostEventKindFromJson('BitLockerKeyRevealed'), HostEventKind.bitLockerKeyRevealed);
    expect(hostEventKindFromJson('BitLockerKeyRotated'), HostEventKind.bitLockerKeyRotated);
    expect(hostEventKindFromJson('AptRepair'), HostEventKind.aptRepair);
  });
}
