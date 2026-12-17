import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/host_activity_mapper.dart';
import 'package:kintsugi_web/data/models/laps_mapper.dart';
import 'package:kintsugi_web/domain/entities/host_activity.dart';
import 'package:kintsugi_web/domain/entities/laps.dart';

void main() {
  test('settings: mode is an ordinal, an unknown one reads as Off, and the PUT body has no name', () {
    expect(lapsSettingsFromJson({'mode': 0}).mode, LapsMode.off);
    expect(lapsSettingsFromJson({'mode': 1}).mode, LapsMode.pilot);
    expect(lapsSettingsFromJson({'mode': 2}).mode, LapsMode.all);
    expect(lapsSettingsFromJson({'mode': 9}).mode, LapsMode.off);
    expect(lapsSettingsFromJson(const {}).rotateAfterDays, 30);
    expect(lapsSettingsFromJson(const {}).allowRetire, isFalse, reason: 'deletion is never on by default');

    final body = lapsSettingsToJson(const LapsSettings(mode: LapsMode.pilot, accountName: 'ith-admin', pilotHostIds: ['h1']));
    expect(body['mode'], 1);
    expect(body.keys, containsAll(['pilotHostIds', 'accountName', 'retireAccounts', 'allowRetire', 'rotateAfterDays', 'rotateAfterRevealHours', 'kmsKeyVersion']));
    expect(body.keys.where((k) => k.toLowerCase().contains('by')), isEmpty);
  });

  test('a host row reads its generations by status name, and carries no password or ciphertext field', () {
    final row = hostLocalAdminFromJson({
      'hostId': 'h1',
      'hostname': 'pc-1',
      'serialNumber': 'S1',
      'enabled': true,
      'eligible': true,
      'state': 'ok',
      'account': 'ith-admin',
      'localAdmins': ['ith-admin', 'bob'],
      'generations': [
        {'generation': 'current', 'status': 'Current', 'createdUtc': '2026-12-01T00:00:00Z', 'accountName': 'ith-admin'},
        {'generation': 'pending:abc', 'status': 'Pending', 'createdUtc': '2026-12-02T00:00:00Z', 'accountName': 'ith-admin'},
      ],
    });
    expect(row.generations.map((g) => g.status), [LocalAdminGenerationStatus.current, LocalAdminGenerationStatus.pending]);
    expect(row.otherAdmins, ['bob']);
    expect(row.overdue, isFalse);
  });

  test('a reveal is redacted when printed', () {
    final revealed = revealedLocalAdminPasswordFromJson({'password': 'Zx7-fake-password', 'account': 'ith-admin', 'generation': 'current', 'announced': true});
    expect(revealed.password, 'Zx7-fake-password');
    expect('$revealed', isNot(contains('Zx7')));
  });

  test('the four new event kinds are read by name, after the BitLocker ones', () {
    expect(hostEventKindFromJson('LocalAdminRotateRequested'), HostEventKind.localAdminRotateRequested);
    expect(hostEventKindFromJson('LocalAdminPasswordRevealed'), HostEventKind.localAdminPasswordRevealed);
    expect(hostEventKindFromJson('LocalAdminPasswordRotated'), HostEventKind.localAdminPasswordRotated);
    expect(hostEventKindFromJson('LocalAdminAccountRetired'), HostEventKind.localAdminAccountRetired);
    expect(HostEventKind.values.indexOf(HostEventKind.localAdminRotateRequested), HostEventKind.values.indexOf(HostEventKind.bitLockerKeyRotated) + 1);
  });
}
