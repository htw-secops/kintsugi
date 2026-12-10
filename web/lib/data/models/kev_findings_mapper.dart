import '../../core/network/json_reader.dart';
import '../../domain/entities/kev_findings.dart';

KevFinding _finding(Map<String, dynamic> json) => KevFinding(
      source: json['source'] as String? ?? '',
      cve: json['cve'] as String? ?? '',
      kb: json['kb'] as String?,
      remediation: json['remediation'] as String?,
      deviceId: json['deviceId'] as String?,
      firstSeenUtc: dateTimeFromJson(json['firstSeenUtc']),
      compliantSinceUtc: dateTimeFromJson(json['compliantSinceUtc']),
      mismatch: json['mismatch'] as bool? ?? false,
      product: json['product'] as String?,
      installedVersion: json['installedVersion'] as String?,
      fixedVersion: json['fixedVersion'] as String?,
      handling: json['handling'] as String? ?? 'report_only',
    );

List<KevFinding> _list(Object? value) =>
    (value as List<dynamic>? ?? const []).map((e) => _finding(e as Map<String, dynamic>)).toList();

/// Reads a `HostKevFindingsDto`.
HostKevFindings hostKevFindingsFromJson(Map<String, dynamic> json) => HostKevFindings(
      open: _list(json['open']),
      staleDuplicates: _list(json['staleDuplicates']),
      falconMismatch: json['falconMismatch'] as bool? ?? false,
      graceHours: (json['graceHours'] as num?)?.toInt() ?? 48,
      falconSynced: json['falconSynced'] as bool? ?? true,
      falconState: json['falconState'] as String? ?? 'ok',
      falconError: json['falconError'] as String?,
      falconLastSyncUtc: dateTimeFromJson(json['falconLastSyncUtc']),
    );
