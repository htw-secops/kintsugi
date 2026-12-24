import '../../core/network/json_reader.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/host.dart';

/// Reads a `HostDto`.
HostSummary hostFromJson(Map<String, dynamic> json) => HostSummary(
      id: json['id'] as String,
      hostname: json['hostname'] as String? ?? '',
      serialNumber: json['serialNumber'] as String? ?? '',
      operatingSystem: json['operatingSystem'] as String?,
      ipAddress: json['ipAddress'] as String?,
      status: enumFromJson(
        json['status'],
        HostStatus.values,
        const ['Unknown', 'Online', 'Offline', 'Decommissioned'],
        HostStatus.unknown,
      ),
      lastSeenUtc: dateTimeFromJson(json['lastSeenUtc']),
      agentVersion: json['agentVersion'] as String?,
      operatingSystemUpdateAvailable: json['operatingSystemUpdateAvailable'] as bool?,
      operatingSystemLatestVersion: json['operatingSystemLatestVersion'] as String?,
      appUpdatesAvailableCount: (json['appUpdatesAvailableCount'] as num?)?.toInt() ?? 0,
      unpatchedCveCount: (json['unpatchedCveCount'] as num?)?.toInt() ?? 0,
      patchedCveCount: (json['patchedCveCount'] as num?)?.toInt() ?? 0,
      removalRequested: json['removalRequested'] as bool? ?? false,
      latestAgentVersion: json['latestAgentVersion'] as String?,
      agentUpdateState: enumFromJson(
        json['agentUpdateState'],
        AgentUpdateState.values,
        const ['Unknown', 'Current', 'Behind', 'NotUpdating'],
        AgentUpdateState.unknown,
      ),
      restartRequiredSinceUtc: dateTimeFromJson(json['restartRequiredSinceUtc']),
      restartRequiredBecause: json['restartRequiredBecause'] as String?,
      organization: _text(json['organization']),
      department: _text(json['department']),
      location: _text(json['location']),
      model: _text(json['model']),
      assignedShortName: _text(json['assignedShortName']),
      hasAssignedPerson: json['hasAssignedPerson'] as bool? ?? false,
      // An older server sends none of these, and a host with no word on its health is shown as
      // healthy rather than alarming: "unknown" would paint every row amber on a server that has
      // simply not been updated yet.
      health: enumFromJson(
        json['health'],
        HostHealthState.values,
        const ['Healthy', 'Pending', 'Problem'],
        HostHealthState.healthy,
      ),
      healthReason: _text(json['healthReason']),
      failedPatchCount: (json['failedPatchCount'] as num?)?.toInt() ?? 0,
      unstable: json['unstable'] as bool? ?? false,
      lastLoggedInUser: json['lastLoggedInUser'] as String?,
      inMaintenance: json['inMaintenance'] as bool? ?? false,
      maintenanceUntilUtc: dateTimeFromJson(json['maintenanceUntilUtc']),
      maintenanceReason: json['maintenanceReason'] as String?,
      trayRunning: json['trayRunning'] as bool?,
      securityAgents: json['securityAgents'] as String?,
      securityAgentsReason: json['securityAgentsReason'] as String?,
      securityAgentDeviceIdChanged: json['securityAgentDeviceIdChanged'] as bool? ?? false,
      // IP-1320. An older server sends none of the three, which reads as null: no column value, never "not in CrowdStrike".
      crowdStrike: _text(json['crowdStrike']),
      crowdStrikeReason: _text(json['crowdStrikeReason']),
      snipe: switch (json['snipe']) {
        final Map<String, dynamic> snipe => hostSnipeFromJson(snipe),
        _ => null,
      },
      membership: _text(json['membership']) ?? 'inUse',
      securityTools: [
        for (final t in (json['securityTools'] as List<dynamic>? ?? const []))
          SecurityTool(
            provider: (t as Map<String, dynamic>)['provider'] as String,
            status: t['status'] as String? ?? 'unknown',
            statusReason: t['statusReason'] as String?,
            version: t['version'] as String?,
            checkedUtc: dateTimeFromJson(t['checkedAtUtc']),
            installEnabled: t['installEnabled'] is bool ? t['installEnabled'] as bool : null,
          ),
      ],
      diskEncryption: _text(json['diskEncryption'])?.toLowerCase(),
      // A word this client does not know reads as null (no signal), never as a missing key.
      recoveryKeyEscrow: switch (json['recoveryKeyEscrow']) {
        final String word => RecoveryKeyEscrow.values.where((v) => v.wireName == word.toLowerCase()).firstOrNull,
        _ => null,
      },
      asset: switch (json['asset']) {
        final Map<String, dynamic> asset => hostAssetFromJson(asset),
        _ => null,
      },
      warrantyEndsUtc: dateTimeFromJson(json['warrantyEndsUtc']),
      warrantySource: _text(json['warrantySource']),
      warrantyCheckedUtc: dateTimeFromJson(json['warrantyCheckedUtc']),
      windowsUpgrade: _text(json['windowsUpgrade']),
      // By name. A server older than IP-1128 sends nothing, which is an end-user device, as every host was then.
      role: hostRoleFromJson(json['role']),
      // IP-1130. By name, and a name this build does not know (a mode a later server adds, or none from an older server)
      // reads as Manual: the mode that does nothing by itself is the one to show when unsure.
      patchMode: enumFromJson(
        json['patchMode'],
        ServerPatchMode.values,
        [for (final mode in ServerPatchMode.values) mode.wireName],
        ServerPatchMode.manual,
      ),
      patchWindow: switch (json['patchWindow']) {
        final Map<String, dynamic> window => serverPatchWindowFromJson(window),
        _ => null,
      },
      patchRunRequestedUtc: dateTimeFromJson(json['patchRunRequestedUtc']),
      patchRunPending: json['patchRunPending'] as bool? ?? false,
      lastServerRunFinishedUtc: dateTimeFromJson(json['lastServerRunFinishedUtc']),
      // IP-1131. Absent (macOS, an older agent, never reported) is null: uptime unknown.
      lastBootUtc: dateTimeFromJson(json['lastBootUtc']),
    );

/// Reads `ServerPatchWindowDto`: the day by name, the start as `HH:mm`, an IANA zone. Anything malformed is no window
/// rather than a wrong one, so the editor starts empty instead of showing a day nobody chose.
ServerPatchWindow? serverPatchWindowFromJson(Map<String, dynamic> json) {
  final day = ServerPatchWindow.dayNames.indexWhere((name) => name.toLowerCase() == _text(json['day'])?.toLowerCase());
  final start = _text(json['start']);
  final hours = (json['hours'] as num?)?.toInt();
  final zone = _text(json['timeZone']);
  if (day < 0 || start == null || !RegExp(r'^\d{2}:\d{2}$').hasMatch(start) || hours == null || zone == null) return null;
  return ServerPatchWindow(day: day + 1, start: start, hours: hours, timeZone: zone);
}

/// Reads `HostDto.snipe` (IP-1320, `HostSnipeDto`).
HostSnipe hostSnipeFromJson(Map<String, dynamic> json) => HostSnipe(
      state: _text(json['state']) ?? 'notInSnipe',
      statusName: _text(json['statusName']),
      statusType: _text(json['statusType']),
      assetTag: _text(json['assetTag']),
      modelName: _text(json['modelName']),
      link: _text(json['link']),
      archived: json['archived'] as bool? ?? false,
      checkedOut: json['checkedOut'] as bool? ?? false,
      pulledUtc: dateTimeFromJson(json['pulledUtc']),
    );

/// Reads `HostDto.asset`. Every field may be absent or null: an older server sends no `asset` at all,
/// and the register itself leaves most of them blank for a device it knows little about.
HostAsset hostAssetFromJson(Map<String, dynamic> json) => HostAsset(
      assetTag: _text(json['assetTag']),
      status: _text(json['status']),
      statusSince: _date(json['statusSince']),
      site: _text(json['site']),
      office: _text(json['office']),
      officeLeaderShortName: _text(json['officeLeaderShortName']),
      deviceType: _text(json['deviceType']),
      refreshDue: _date(json['refreshDue']),
      warrantyEnd: _date(json['warrantyEnd']),
      checks: [
        for (final check in listFromJson(json['checks'], (c) => c))
          if (_text(check['tag']) case final tag?)
            AssetCheck(key: _text(check['key']) ?? '', label: _text(check['label']) ?? tag, tag: tag),
      ],
      workflows: [
        for (final flow in listFromJson(json['workflows'], (w) => w))
          if (_text(flow['kind']) case final kind?)
            AssetWorkflow(
              kind: kind,
              state: _text(flow['state']),
              since: _date(flow['since']),
              url: _https(flow['url']),
            ),
      ],
      assetUrl: _https(json['assetUrl']),
      registerUrl: _https(json['registerUrl']),
      receivedAtUtc: dateTimeFromJson(json['receivedAtUtc']),
    );

/// A string field where "" means the same as null, so a cleared value and an absent one are one thing
/// on screen.
String? _text(Object? raw) => raw is String && raw.trim().isNotEmpty ? raw.trim() : null;

/// A `yyyy-MM-dd` date, read as a local midnight. Only the first ten characters, and never through
/// `toLocal`, so a day is never shifted into the one before by the browser's offset.
DateTime? _date(Object? raw) {
  final text = _text(raw);
  return text == null || text.length < 10 ? null : DateTime.tryParse(text.substring(0, 10));
}

/// A link the panel opens in a new tab: https only. The server already drops anything else; this is
/// the client not taking that on trust for a link an administrator clicks from a signed-in session.
String? _https(Object? raw) {
  final text = _text(raw);
  return text != null && Uri.tryParse(text)?.scheme == 'https' ? text : null;
}

/// Reads the answer of `GET /api/hosts/{id}/assigned-person`.
AssignedPerson assignedPersonFromJson(Map<String, dynamic> json) =>
    AssignedPerson(name: _text(json['name']), email: _text(json['email']));

/// Reads the answer of `POST /api/hosts/import`.
HostProfileImportResult importResultFromJson(Map<String, dynamic> json) => HostProfileImportResult(
      matched: (json['matched'] as num?)?.toInt() ?? 0,
      notFound: (json['notFound'] as num?)?.toInt() ?? 0,
      updated: (json['updated'] as num?)?.toInt() ?? 0,
    );

/// A `HostRole` by its name (IP-1128), as a host, a software title and a baseline all send it (IP-1141). Anything this
/// build does not know, or nothing from a server that predates the field, is an end-user device: what every host and
/// every rule was before servers existed.
HostRole hostRoleFromJson(Object? raw) => enumFromJson(
      raw,
      HostRole.values,
      [for (final role in HostRole.values) role.wireName],
      HostRole.endUserDevice,
    );
