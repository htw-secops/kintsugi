import '../../core/network/json_reader.dart';
import '../../domain/entities/security_agent_install.dart';

/// Reads a `SecurityAgentInstallJobDto`.
SecurityAgentInstall securityAgentInstallFromJson(Map<String, dynamic> json) =>
    SecurityAgentInstall(
      id: json['id'] as String? ?? '',
      provider: json['provider'] as String? ?? '',
      version: json['version'] as String? ?? '',
      status: json['status'] as String? ?? '',
      reason: json['reason'] as String?,
      error: json['error'] as String?,
      attempts: (json['attempts'] as num?)?.toInt() ?? 1,
      flaggedForIt: json['flaggedForIt'] as bool? ?? false,
      createdAtUtc: dateTimeFromJson(json['createdAtUtc']),
      lastStartedUtc: dateTimeFromJson(json['lastStartedUtc']),
      installedUtc: dateTimeFromJson(json['installedUtc']),
      verifiedUtc: dateTimeFromJson(json['verifiedUtc']),
      restartRequired: json['restartRequired'] as bool? ?? false,
    );
