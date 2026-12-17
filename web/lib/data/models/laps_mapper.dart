/// Reads `LapsSettingsDto`, `HostLocalAdminDto` and `RevealedLocalAdminPasswordDto` (`Kintsugi.Application/Laps/`, IP-1272).
/// Hand-mirrored — see `.claude/rules/hand-mirrored-dtos.md`; `test/data/laps_mapper_test.dart` pins it.
library;

import '../../core/network/json_reader.dart';
import '../../domain/entities/laps.dart';

List<String> _strings(Object? raw) => raw is List ? [for (final item in raw) if (item != null) item.toString()] : const [];

LapsSettings lapsSettingsFromJson(Map<String, dynamic> json) => LapsSettings(
      // Absent or unknown reads as Off, the quieter claim.
      mode: enumFromJson(json['mode'], LapsMode.values, const ['Off', 'Pilot', 'All'], LapsMode.off),
      pilotHostIds: _strings(json['pilotHostIds']),
      accountName: json['accountName'] as String? ?? '',
      retireAccounts: _strings(json['retireAccounts']),
      allowRetire: json['allowRetire'] as bool? ?? false,
      rotateAfterDays: (json['rotateAfterDays'] as num?)?.toInt() ?? 30,
      rotateAfterRevealHours: (json['rotateAfterRevealHours'] as num?)?.toInt() ?? 24,
      kmsKeyVersion: json['kmsKeyVersion'] as String? ?? '',
      keyAlgorithm: json['keyAlgorithm'] as String? ?? '',
      keyFingerprint: json['keyFingerprint'] as String? ?? '',
      policySigned: json['policySigned'] as bool? ?? false,
      updatedBy: json['updatedBy'] as String?,
      updatedUtc: dateTimeFromJson(json['updatedUtc']),
    );

/// The body of the settings PUT. No name: the server takes it from the session.
Map<String, Object?> lapsSettingsToJson(LapsSettings settings) => {
      'mode': settings.mode.index,
      'pilotHostIds': settings.pilotHostIds,
      'accountName': settings.accountName,
      'retireAccounts': settings.retireAccounts,
      'allowRetire': settings.allowRetire,
      'rotateAfterDays': settings.rotateAfterDays,
      'rotateAfterRevealHours': settings.rotateAfterRevealHours,
      'kmsKeyVersion': settings.kmsKeyVersion,
    };

LocalAdminPassword localAdminPasswordFromJson(Map<String, dynamic> json) => LocalAdminPassword(
      id: json['id']?.toString() ?? '',
      generationId: json['generationId']?.toString() ?? '',
      hostId: json['hostId']?.toString(),
      hostname: json['hostname'] as String? ?? '',
      serialNumber: json['serialNumber'] as String? ?? '',
      accountName: json['accountName'] as String? ?? '',
      // Absent reads as previous, the quieter claim.
      status: enumFromJson(
        json['status'],
        LocalAdminGenerationStatus.values,
        const ['Pending', 'Current', 'Previous'],
        LocalAdminGenerationStatus.previous,
      ),
      createdUtc: dateTimeFromJson(json['createdUtc']),
      hostRemoved: json['hostRemoved'] as bool? ?? false,
    );

List<LocalAdminPassword> localAdminPasswordsFromJson(Object? raw) => listFromJson(raw, localAdminPasswordFromJson);

HostLocalAdmin hostLocalAdminFromJson(Map<String, dynamic> json) => HostLocalAdmin(
      hostId: json['hostId']?.toString() ?? '',
      hostname: json['hostname'] as String? ?? '',
      serialNumber: json['serialNumber'] as String? ?? '',
      enabled: json['enabled'] as bool? ?? false,
      eligible: json['eligible'] as bool? ?? false,
      state: json['state'] as String? ?? 'unknown',
      account: json['account'] as String? ?? '',
      lastRotatedUtc: dateTimeFromJson(json['lastRotatedUtc']),
      nextRotationUtc: dateTimeFromJson(json['nextRotationUtc']),
      rotatePending: json['rotatePending'] as bool? ?? false,
      proof: json['proof'] as String? ?? '',
      consolePath: json['consolePath'] as String? ?? '',
      localAdmins: _strings(json['localAdmins']),
      legacyPresent: _strings(json['legacyPresent']),
      lastReportUtc: dateTimeFromJson(json['lastReportUtc']),
      lastError: json['lastError'] as String?,
      overdue: json['overdue'] as bool? ?? false,
      generations: localAdminPasswordsFromJson(json['generations']),
    );

List<HostLocalAdmin> hostLocalAdminsFromJson(Object? raw) => listFromJson(raw, hostLocalAdminFromJson);

RevealedLocalAdminPassword revealedLocalAdminPasswordFromJson(Map<String, dynamic> json) => RevealedLocalAdminPassword(
      password: json['password'] as String? ?? '',
      account: json['account'] as String? ?? '',
      generationId: json['generationId']?.toString() ?? '',
      rotatesBy: dateTimeFromJson(json['rotatesBy']),
      announced: json['announced'] as bool? ?? false,
    );
