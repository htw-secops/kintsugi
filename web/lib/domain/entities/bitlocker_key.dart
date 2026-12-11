import 'package:equatable/equatable.dart';

/// An escrowed BitLocker recovery key as a list shows it (IP-1158), mirroring `BitLockerKeyDto`. **No password**: the only
/// thing that carries one is [RevealedBitLockerKey], which exists only inside the reveal dialog.
class BitLockerKey extends Equatable {
  const BitLockerKey({
    required this.id,
    required this.hostId,
    required this.hostname,
    required this.serialNumber,
    required this.mountPoint,
    required this.protectorId,
    required this.firstEscrowedUtc,
    required this.lastSeenUtc,
    required this.current,
    required this.supersededUtc,
    required this.hostRemoved,
    required this.lastRevealedUtc,
    required this.lastRevealedBy,
    this.rotationPending = false,
  });

  final String id;

  /// Null once the host's record was deleted; the key is kept (a laptop that comes back may need it).
  final String? hostId;
  final String hostname;
  final String serialNumber;
  final String mountPoint;

  /// BitLocker's key ID, in braces. The recovery screen shows its first 8 characters as "Key ID".
  final String protectorId;
  final DateTime firstEscrowedUtc;
  final DateTime lastSeenUtc;

  /// Still on the PC, as of its last check-in. A superseded key was removed or rotated there, and is kept for a disk
  /// restored from an older image.
  final bool current;
  final DateTime? supersededUtc;
  final bool hostRemoved;
  final DateTime? lastRevealedUtc;
  final String? lastRevealedBy;

  /// A reveal asked the PC to replace this key and it still has it (IP-1160): shown as "Rotation pending" until the PC
  /// reports the volume without it.
  final bool rotationPending;

  /// The part of [protectorId] the recovery screen shows: its first 8 characters, without the brace.
  String get shortId {
    final bare = protectorId.replaceAll(RegExp(r'[{}]'), '');
    return bare.length > 8 ? bare.substring(0, 8) : bare;
  }

  @override
  List<Object?> get props => [
        id,
        hostId,
        hostname,
        serialNumber,
        mountPoint,
        protectorId,
        firstEscrowedUtc,
        lastSeenUtc,
        current,
        supersededUtc,
        hostRemoved,
        lastRevealedUtc,
        lastRevealedBy,
        rotationPending,
      ];
}

/// The answer to a reveal: the password, once. Held by the reveal dialog's cubit and nowhere else, and cleared when the
/// dialog closes. Not `stringify`: its `toString` is the class name, so a log or a test failure cannot print it.
class RevealedBitLockerKey extends Equatable {
  const RevealedBitLockerKey({required this.id, required this.protectorId, required this.recoveryPassword});

  final String id;
  final String protectorId;
  final String recoveryPassword;

  @override
  List<Object?> get props => [id, protectorId, recoveryPassword];

  @override
  String toString() => 'RevealedBitLockerKey($protectorId, [redacted])';
}
