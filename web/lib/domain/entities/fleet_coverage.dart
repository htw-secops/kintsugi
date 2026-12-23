import 'package:equatable/equatable.dart';

/// One list of the Autonomy page's Coverage panel (IP-1320), mirroring `CoverageListDto<T>`: the real [count], and at most
/// 1,000 [items] ([truncated] when the count is higher).
class CoverageList<T> extends Equatable {
  const CoverageList({this.count = 0, this.truncated = false, this.items = const []});

  final int count;
  final bool truncated;
  final List<T> items;

  @override
  List<Object?> get props => [count, truncated, items];
}

/// A CrowdStrike device no Kintsugi host matches (`CoverageFalconDeviceDto`).
class CoverageDevice extends Equatable {
  const CoverageDevice({this.hostname, this.serial, this.platform, this.productType, this.lastSeenUtc, this.agentVersion});

  final String? hostname;
  final String? serial;
  final String? platform;
  final String? productType;
  final DateTime? lastSeenUtc;
  final String? agentVersion;

  @override
  List<Object?> get props => [hostname, serial, platform, productType, lastSeenUtc, agentVersion];
}

/// A Kintsugi host (`CoverageHostDto`). [word] is its CrowdStrike word in the first list; [reason] says why in the Snipe-IT one.
class CoverageHost extends Equatable {
  const CoverageHost({
    required this.hostId,
    required this.hostname,
    required this.serial,
    this.platform,
    this.word,
    this.reason,
    this.lastSeenUtc,
  });

  final String hostId;
  final String hostname;
  final String serial;
  final String? platform;
  final String? word;
  final String? reason;
  final DateTime? lastSeenUtc;

  @override
  List<Object?> get props => [hostId, hostname, serial, platform, word, reason, lastSeenUtc];
}

/// A host Snipe-IT says is finished with that still checks in (`CoverageRetiredHostDto`).
class CoverageRetiredHost extends Equatable {
  const CoverageRetiredHost({
    required this.hostId,
    required this.hostname,
    required this.serial,
    this.snipeStatus,
    this.assetTag,
    this.link,
    this.lastSeenUtc,
  });

  final String hostId;
  final String hostname;
  final String serial;
  final String? snipeStatus;
  final String? assetTag;
  final String? link;
  final DateTime? lastSeenUtc;

  @override
  List<Object?> get props => [hostId, hostname, serial, snipeStatus, assetTag, link, lastSeenUtc];
}

/// A deployed Snipe-IT asset no Kintsugi host has the serial of (`CoverageSnipeAssetDto`). No person.
class CoverageSnipeAsset extends Equatable {
  const CoverageSnipeAsset({this.assetTag, this.serial, this.model, this.status, this.link, this.reason});

  final String? assetTag;
  final String? serial;
  final String? model;
  final String? status;
  final String? link;

  /// Set when the asset's serial is empty or a placeholder, so no host can match it.
  final String? reason;

  @override
  List<Object?> get props => [assetTag, serial, model, status, link, reason];
}

/// `GET /api/admin/autonomy/coverage` (`CoverageDto`). With [crowdStrikeAvailable] false the first two lists are empty and the
/// panel shows "—"; with [snipePulledUtc] null the last three are.
class FleetCoverage extends Equatable {
  const FleetCoverage({
    required this.crowdStrikeAvailable,
    this.crowdStrikePulledUtc,
    this.snipePulledUtc,
    this.inCrowdStrikeNotKintsugi = const CoverageList(),
    this.inKintsugiNotCrowdStrike = const CoverageList(),
    this.notInSnipe = const CoverageList(),
    this.retiredButOnline = const CoverageList(),
    this.deployedNotInKintsugi = const CoverageList(),
    this.onlineInCrowdStrikeSilentInKintsugi = const CoverageList(),
  });

  final bool crowdStrikeAvailable;
  final DateTime? crowdStrikePulledUtc;
  final DateTime? snipePulledUtc;
  final CoverageList<CoverageDevice> inCrowdStrikeNotKintsugi;
  final CoverageList<CoverageHost> inKintsugiNotCrowdStrike;
  final CoverageList<CoverageHost> notInSnipe;
  final CoverageList<CoverageRetiredHost> retiredButOnline;
  final CoverageList<CoverageSnipeAsset> deployedNotInKintsugi;

  /// IP-1343: hosts CrowdStrike saw in the last day, 24 hours or more after they last checked in to Kintsugi: the agent is not
  /// reaching the server. The sixth number; empty (and "—") with [crowdStrikeAvailable] false.
  final CoverageList<CoverageHost> onlineInCrowdStrikeSilentInKintsugi;

  bool get snipeAvailable => snipePulledUtc != null;

  @override
  List<Object?> get props => [
        crowdStrikeAvailable,
        crowdStrikePulledUtc,
        snipePulledUtc,
        inCrowdStrikeNotKintsugi,
        inKintsugiNotCrowdStrike,
        notInSnipe,
        retiredButOnline,
        deployedNotInKintsugi,
        onlineInCrowdStrikeSilentInKintsugi,
      ];
}
