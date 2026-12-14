/// Reads `BitLockerKeyDto` and `RevealedBitLockerKeyDto` (`Kintsugi.Application/BitLockerKeys/`, IP-1158). Hand-mirrored —
/// see `.claude/rules/hand-mirrored-dtos.md`; `test/data/bitlocker_key_mapper_test.dart` pins it.
library;

import '../../core/network/json_reader.dart';
import '../../domain/entities/bitlocker_key.dart';

String? _text(Object? raw) => raw is String && raw.isNotEmpty ? raw : null;

BitLockerKey bitLockerKeyFromJson(Map<String, dynamic> json) => BitLockerKey(
      id: json['id']?.toString() ?? '',
      hostId: _text(json['hostId']),
      hostname: json['hostname'] as String? ?? '',
      serialNumber: json['serialNumber'] as String? ?? '',
      mountPoint: json['mountPoint'] as String? ?? '',
      protectorId: json['protectorId'] as String? ?? '',
      firstEscrowedUtc: dateTimeRequiredFromJson(json['firstEscrowedUtc']),
      lastSeenUtc: dateTimeRequiredFromJson(json['lastSeenUtc']),
      // Absent reads as superseded, the quieter claim: a key is never shown as current on a guess.
      current: json['current'] as bool? ?? false,
      supersededUtc: dateTimeFromJson(json['supersededUtc']),
      hostRemoved: json['hostRemoved'] as bool? ?? false,
      lastRevealedUtc: dateTimeFromJson(json['lastRevealedUtc']),
      lastRevealedBy: _text(json['lastRevealedBy']),
      // Absent (an older server) is no rotation asked for.
      rotationPending: json['rotationPending'] as bool? ?? false,
    );

List<BitLockerKey> bitLockerKeysFromJson(Object? raw) => listFromJson(raw, bitLockerKeyFromJson);

RevealedBitLockerKey revealedBitLockerKeyFromJson(Map<String, dynamic> json) => RevealedBitLockerKey(
      id: json['id']?.toString() ?? '',
      protectorId: json['protectorId'] as String? ?? '',
      recoveryPassword: json['recoveryPassword'] as String? ?? '',
    );
