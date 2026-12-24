import 'package:equatable/equatable.dart';

import 'enums.dart';

/// How a host is doing, in three states, decided by the server. Mirrors the `health` string of
/// `HostDto`.
///
/// **Problem**: the host has a patch that failed. (An unstable host is not a state: see [HostSummary.unstable].) **Pending**: nothing is broken but
/// something is waiting: its agent is behind, or it has not been seen for days. **Healthy**: neither.
/// The same three colours (green, amber, red) are used everywhere the Hosts screen shows it.
enum HostHealthState {
  healthy('Healthy'),
  pending('Pending'),
  problem('Problem');

  const HostHealthState(this.label);

  final String label;

  /// Worst first, the order the Health column sorts in.
  int get severity => switch (this) {
        HostHealthState.problem => 0,
        HostHealthState.pending => 1,
        HostHealthState.healthy => 2,
      };
}

/// The person a host is assigned to, as the administrator sees them **after pressing Reveal**.
/// Mirrors the answer of `GET /api/hosts/{id}/assigned-person`. Either part can be null: the person
/// may have been imported without an email, or the name not at all.
/// `HostDto.RecoveryKeyEscrow` (IP-1158), on the wire as `escrowed` or `missing`.
enum RecoveryKeyEscrow {
  escrowed('escrowed', 'Escrowed'),

  /// BitLocker is on or suspended and Kintsugi holds no current recovery key: "Key not escrowed".
  missing('missing', 'Not escrowed');

  const RecoveryKeyEscrow(this.wireName, this.label);

  final String wireName;
  final String label;
}

class AssignedPerson extends Equatable {
  const AssignedPerson({this.name, this.email});

  final String? name;
  final String? email;

  @override
  List<Object?> get props => [name, email];
}

/// One row of an import: a host's serial number and only the columns the administrator chose to
/// send. A field that is null is not in the request at all.
class HostProfileImportRow extends Equatable {
  const HostProfileImportRow({
    required this.serialNumber,
    this.department,
    this.location,
    this.model,
    this.assignedName,
    this.assignedEmail,
  });

  final String serialNumber;
  final String? department;
  final String? location;
  final String? model;
  final String? assignedName;
  final String? assignedEmail;

  Map<String, dynamic> toJson() => {
        'serialNumber': serialNumber,
        if (department != null) 'department': department,
        if (location != null) 'location': location,
        if (model != null) 'model': model,
        if (assignedName != null) 'assignedName': assignedName,
        if (assignedEmail != null) 'assignedEmail': assignedEmail,
      };

  @override
  List<Object?> get props => [serialNumber, department, location, model, assignedName, assignedEmail];
}

/// What an import did: how many rows matched a host by serial number, how many did not, and how
/// many hosts were actually changed.
class HostProfileImportResult extends Equatable {
  const HostProfileImportResult({required this.matched, required this.notFound, required this.updated});

  final int matched;
  final int notFound;
  final int updated;

  @override
  List<Object?> get props => [matched, notFound, updated];
}

/// One finding the asset register made about a device ("In use, but signed in by someone else"),
/// mirroring an entry of `HostDto.asset.checks`. **Shown, never computed**: the register is what knows
/// the holder, the status and the rules, so the client draws [tag] and [label] as sent and never
/// works one out itself (comparing the holder with the last logged-in user here would be a second
/// author of the rule, free to disagree with the register's).
class AssetCheck extends Equatable {
  const AssetCheck({required this.key, required this.label, required this.tag});

  /// The register's stable name for the check (`wrong_holder`). Not shown.
  final String key;

  /// The sentence a reader sees.
  final String label;

  /// The short badge text.
  final String tag;

  @override
  List<Object?> get props => [key, label, tag];
}

/// A request open against a device in the asset register (a claim, a return), status only:
/// what kind, where it is, since when, and a link to it. Mirrors an entry of `HostDto.asset.workflows`.
class AssetWorkflow extends Equatable {
  const AssetWorkflow({required this.kind, this.state, this.since, this.url});

  final String kind;
  final String? state;
  final DateTime? since;

  /// https only; the mapper drops anything else.
  final String? url;

  @override
  List<Object?> get props => [kind, state, since, url];
}

/// What Snipe-IT says about a host, mirroring `HostDto.snipe` (IP-1320). [state] is `matched`, `notInSnipe`, `duplicate` or
/// `unmatchableSerial`. Null on the host until the first Snipe-IT sync has run, and on an older server. Not [HostAsset.status],
/// which is the asset register's own word. No person: [checkedOut] is only whether Snipe has it checked out.
class HostSnipe extends Equatable {
  const HostSnipe({
    required this.state,
    this.statusName,
    this.statusType,
    this.assetTag,
    this.modelName,
    this.link,
    this.archived = false,
    this.checkedOut = false,
    this.pulledUtc,
  });

  final String state;
  final String? statusName;

  /// Snipe's status type: `deployable`, `pending`, `undeployable` or `archived`.
  final String? statusType;
  final String? assetTag;
  final String? modelName;

  /// The asset's page in Snipe-IT: set only when the saved address is https.
  final String? link;
  final bool archived;
  final bool checkedOut;
  final DateTime? pulledUtc;

  @override
  List<Object?> get props => [state, statusName, statusType, assetTag, modelName, link, archived, checkedOut, pulledUtc];
}

/// What the asset register says about a host, mirroring `HostDto.asset`. Null on the host when the
/// register does not list its serial, or no register is configured; every field here may be null too.
///
/// The holder is deliberately not here: the server writes it into the host's assigned person, so it
/// is shown through [HostSummary.assignedShortName] and the panel's Reveal, which keep the
/// personal-data fence and its recorded reveal.
class HostAsset extends Equatable {
  const HostAsset({
    this.assetTag,
    this.status,
    this.statusSince,
    this.site,
    this.office,
    this.officeLeaderShortName,
    this.deviceType,
    this.refreshDue,
    this.warrantyEnd,
    this.checks = const [],
    this.workflows = const [],
    this.assetUrl,
    this.registerUrl,
    this.receivedAtUtc,
  });

  final String? assetTag;
  final String? status;

  /// Dates only: the register sends `yyyy-MM-dd`, read as a local midnight so the day never shifts.
  final DateTime? statusSince;
  final String? site;
  final String? office;

  /// Short form only ("Sam E."), like [HostSummary.assignedShortName].
  final String? officeLeaderShortName;
  final String? deviceType;
  final DateTime? refreshDue;
  final DateTime? warrantyEnd;
  final List<AssetCheck> checks;
  final List<AssetWorkflow> workflows;

  /// The device's record in whatever asset-management system the register reads. The panel labels it
  /// "Asset record", never by product, since that system is the deployment's choice.
  final String? assetUrl;

  /// The device's page in the register itself.
  final String? registerUrl;

  /// When Kintsugi last received this from the register.
  final DateTime? receivedAtUtc;

  @override
  List<Object?> get props => [
        assetTag,
        status,
        statusSince,
        site,
        office,
        officeLeaderShortName,
        deviceType,
        refreshDue,
        warrantyEnd,
        checks,
        workflows,
        assetUrl,
        registerUrl,
        receivedAtUtc,
      ];
}

/// A host in the fleet, as the Hosts screen lists it. Mirrors `HostDto`.
class HostSummary extends Equatable {
  const HostSummary({
    required this.id,
    required this.hostname,
    required this.serialNumber,
    required this.operatingSystem,
    required this.ipAddress,
    required this.status,
    required this.lastSeenUtc,
    required this.agentVersion,
    required this.operatingSystemUpdateAvailable,
    required this.operatingSystemLatestVersion,
    required this.appUpdatesAvailableCount,
    required this.unpatchedCveCount,
    required this.patchedCveCount,
    required this.removalRequested,
    this.latestAgentVersion,
    this.agentUpdateState = AgentUpdateState.unknown,
    this.restartRequiredSinceUtc,
    this.restartRequiredBecause,
    this.organization,
    this.department,
    this.location,
    this.model,
    this.assignedShortName,
    this.hasAssignedPerson = false,
    this.health = HostHealthState.healthy,
    this.healthReason,
    this.failedPatchCount = 0,
    this.unstable = false,
    this.lastLoggedInUser,
    this.inMaintenance = false,
    this.maintenanceUntilUtc,
    this.maintenanceReason,
    this.trayRunning,
    this.securityAgents,
    this.securityAgentsReason,
    this.securityAgentDeviceIdChanged = false,
    this.crowdStrike,
    this.crowdStrikeReason,
    this.snipe,
    this.membership = 'inUse',
    this.securityTools = const [],
    this.diskEncryption,
    this.recoveryKeyEscrow,
    this.asset,
    this.warrantyEndsUtc,
    this.warrantySource,
    this.warrantyCheckedUtc,
    this.windowsUpgrade,
    this.role = HostRole.endUserDevice,
    this.patchMode = ServerPatchMode.manual,
    this.patchWindow,
    this.patchRunRequestedUtc,
    this.patchRunPending = false,
    this.lastServerRunFinishedUtc,
    this.lastBootUtc,
  });

  /// Whether the host is an end-user device or a server, as its agent last detected it, mirroring
  /// `HostDto.Role` (IP-1128). The Hosts page's switch shows each side apart (IP-1129).
  final HostRole role;

  /// When this server may patch itself (IP-1130). Manual on every end-user device, where it means nothing.
  final ServerPatchMode patchMode;

  /// The saved weekly window, or null when none has been saved. Kept by the server when the mode is not Window.
  final ServerPatchWindow? patchWindow;

  /// When Do now was last pressed, and whether it still waits for a run that finished after it.
  final DateTime? patchRunRequestedUtc;
  final bool patchRunPending;

  /// When the server's agent last reported a server patch run finished: "Last patched".
  final DateTime? lastServerRunFinishedUtc;

  /// When the host last booted, as its agent last reported it (`HostDto.lastBootUtc`, IP-1131; Windows and Linux agents
  /// only). The Servers view shows it as uptime ([serverUptimeText]). Null until an agent that reports it checks in.
  final DateTime? lastBootUtc;

  /// What the device's agent last found for each security tool (CrowdStrike today, any brand tomorrow).
  final List<SecurityTool> securityTools;

  final String id;
  final String hostname;

  /// The host's own identity — it becomes the certificate CN every authenticated request is
  /// checked against. On Windows and Linux it is frequently a placeholder the agent refuses to
  /// enroll with, which is why it is worth showing rather than hiding as an internal key.
  final String serialNumber;

  final String? operatingSystem;
  final String? ipAddress;
  final HostStatus status;
  final DateTime? lastSeenUtc;

  /// The version the host's agent reported on its last check-in, mirroring
  /// `HostDto.AgentVersion`. Null when the agent predates the field and has never reported one —
  /// the server keeps whatever it last heard rather than clearing it, so null means "never", not
  /// "not this time".
  final String? agentVersion;

  /// Tri-state on purpose: null is "not checked", which is a different thing from "up to date"
  /// and has to read differently on screen.
  final bool? operatingSystemUpdateAvailable;

  final String? operatingSystemLatestVersion;
  final int appUpdatesAvailableCount;

  /// CVEs on this host not confirmed fixed: applications with an update available or never
  /// researched, and the operating system — and every distribution package it shipped, which has
  /// no upgrade path of its own but is patched by the same OS update — when an OS update is
  /// pending or has never been checked. Anything short of a confirmed-current verdict lands here
  /// rather than being dropped as a coverage gap.
  final int unpatchedCveCount;

  /// CVEs matched against an application, or against the OS and its packages when no OS update is
  /// pending, confirmed already current — a CVE the latest known version does not fix, rather than
  /// one patching would clear.
  final int patchedCveCount;

  /// True once removal has been requested and the agent has not yet confirmed it uninstalled
  /// itself.
  final bool removalRequested;

  /// The newest agent published for this host's own platform (Windows, macOS and Linux agents have
  /// separate version numbers), or null when there is none to compare with.
  final String? latestAgentVersion;

  /// Whether [agentVersion] is behind that, and whether it looks stuck. Decided by the server.
  final AgentUpdateState agentUpdateState;
  /// When the host first said it needs a restart for updates it has already installed, or null when
  /// it does not (or cannot say: only the Linux agent reports it).
  final DateTime? restartRequiredSinceUtc;

  /// What asked for it, as the host names it.
  final String? restartRequiredBecause;

  /// Who was logged on at the host's last check-in that found anybody, comma-separated, mirroring
  /// `HostDto.LastLoggedInUser`. Null until an agent that reports it has found somebody; the server
  /// keeps it while nobody is logged on, so a laptop at its login window is still found by its owner.
  final String? lastLoggedInUser;

  /// An administrator put this host in maintenance mode: the server gives it no patch work and refuses Patch now.
  /// The host stays on and keeps checking in. [maintenanceUntilUtc] null means until somebody ends it.
  final bool inMaintenance;
  final DateTime? maintenanceUntilUtc;
  final String? maintenanceReason;

  /// Whether the person signed in at the console had a Kintsugi tray app running, mirroring
  /// `HostDto.TrayRunning` (IP-994). False is a user with no icon and no patch prompts, and the server
  /// then makes the host Pending with the reason. Null is unknown: only the Windows agent reports it,
  /// from 0.38.0, and the server keeps the last answer while nobody is signed in.
  final bool? trayRunning;

  /// The host's security agent coverage, mirroring `HostDto.SecurityAgents`: `OK`, `MISSING`, `STOPPED`,
  /// `DEGRADED` or `UNKNOWN`, the worst of the providers the server expects on this platform. Null when none is
  /// expected. A provider that has not reported (an older agent) is `UNKNOWN`, never `MISSING`.
  final String? securityAgents;

  /// Which provider caused [securityAgents] and why, in a sentence.
  final String? securityAgentsReason;

  /// The Hosts page's CrowdStrike word (IP-1320), mirroring `HostDto.CrowdStrike`: the worse of what the Kintsugi agent sees
  /// on the device and what CrowdStrike's own cloud says. One of `contained`, `notInstalled`, `stopped`, `notInCrowdStrike`,
  /// `notSeen`, `reducedFunctionality`, `degraded`, `unknown`, `ok`; null when Falcon is not expected here, and for an older
  /// server. An unknown word from a later server is shown as unknown.
  final String? crowdStrike;

  /// Both views in plain words, for the tooltip.
  final String? crowdStrikeReason;

  /// What Snipe-IT says about this host (IP-1320); null before the first Snipe-IT sync.
  final HostSnipe? snipe;

  /// Whose the device is (IP-1343, `HostDto.membership`): `inUse`, `stockReady`, `stockRetiring` or `unknown`. Read from Snipe-IT's status
  /// type, never its label. A server, a host before the first Snipe-IT sync and an older server's host are `inUse`.
  final String membership;

  /// IT stock waiting for a wipe or disposal: nobody's PC, so the Hosts tiles and Patch Health leave it out of their figures.
  bool get isRetiringStock => membership == 'stockRetiring';

  /// A security agent has reported more than one device id for this host, so the vendor's tool probably holds an
  /// old duplicate record to clean up.
  final bool securityAgentDeviceIdChanged;

  /// The system volume's encryption as the agent last reported it, mirroring `HostDto.DiskEncryption`:
  /// `on`, `off`, `suspended` (encrypted, protection suspended) or `unknown` (the check could not tell).
  /// Null is an agent too old to report it; the server keeps the last answer through a null.
  final String? diskEncryption;

  /// Whether Kintsugi holds a current BitLocker recovery key for this host (IP-1158), mirroring
  /// `HostDto.RecoveryKeyEscrow`. Null where the question does not arise: not Windows, or BitLocker not on or suspended.
  final RecoveryKeyEscrow? recoveryKeyEscrow;

  /// What the asset register says about this host, or null when it does not list it.
  final HostAsset? asset;

  /// The warranty end date the server's vendor lookup found by serial number (Settings > Warranty), and
  /// which vendor said so: "HP" or "Microsoft". Checked with no end date means no configured vendor
  /// recognised the serial; never checked leaves all three null.
  final DateTime? warrantyEndsUtc;
  final String? warrantySource;
  final DateTime? warrantyCheckedUtc;

  /// Why a Windows PC below the patching policy's target release is not being upgraded, and what Kintsugi is doing
  /// about it, in the server's words (`FeatureUpgradeStatus.cs`): "Not eligible for Windows 11: ...", "Kintsugi is
  /// repairing Windows' upgrade check", "Upgrading from Kintsugi's Windows ISO". Null when nothing is stuck.
  final String? windowsUpgrade;

  bool get restartRequired => restartRequiredSinceUtc != null;

  /// Where the host belongs, as an administrator or an import set them. All null until somebody does:
  /// the agent knows none of it.
  final String? organization;
  final String? department;
  final String? location;

  /// The hardware model. Comes from an import for now; the agents do not report it yet.
  final String? model;

  /// First name and the initial of the surname ("Alex M."), made by the **server**. The full name and
  /// the email never come in the list: they are fetched, and audited, only when an administrator
  /// presses Reveal.
  final String? assignedShortName;

  /// Whether a name or email is stored at all, so the panel can say "not set yet" without asking.
  final bool hasAssignedPerson;

  /// The three-state health the server worked out, and the sentence behind it ("2 failed
  /// patches", "Agent behind", "Not seen for 3 days"). Healthy has no reason.
  final HostHealthState health;
  final String? healthReason;
  final int failedPatchCount;
  final bool unstable;

  /// True while the host has checked in within the last interval. The Hosts screen calls it
  /// "Connected"; here it is only that — agents check in hourly, they do not hold a socket open.
  bool get isConnected => status == HostStatus.online;

  @override
  List<Object?> get props => [
        id,
        hostname,
        serialNumber,
        operatingSystem,
        ipAddress,
        status,
        lastSeenUtc,
        agentVersion,
        operatingSystemUpdateAvailable,
        operatingSystemLatestVersion,
        appUpdatesAvailableCount,
        unpatchedCveCount,
        patchedCveCount,
        removalRequested,
        latestAgentVersion,
        agentUpdateState,
        restartRequiredSinceUtc,
        restartRequiredBecause,
        organization,
        department,
        location,
        model,
        assignedShortName,
        hasAssignedPerson,
        health,
        healthReason,
        failedPatchCount,
        unstable,
        lastLoggedInUser,
        inMaintenance,
        maintenanceUntilUtc,
        maintenanceReason,
        trayRunning,
        securityAgents,
        securityAgentsReason,
        crowdStrike,
        crowdStrikeReason,
        snipe,
        membership,
        securityAgentDeviceIdChanged,
        diskEncryption,
        recoveryKeyEscrow,
        asset,
        warrantyEndsUtc,
        warrantySource,
        warrantyCheckedUtc,
        windowsUpgrade,
        role,
        patchMode,
        patchWindow,
        patchRunRequestedUtc,
        patchRunPending,
        lastServerRunFinishedUtc,
        lastBootUtc,
      ];
}

/// A server's weekly maintenance window, mirroring `ServerPatchWindowDto` (IP-1130): it opens on [day] at [start] (wall-clock
/// time in [timeZone], an IANA name) and stays open [hours] hours. The zone is the admin's browser's when it was saved, and
/// the Kintsugi server judges the window in it, never in the server machine's own clock.
class ServerPatchWindow extends Equatable {
  const ServerPatchWindow({required this.day, required this.start, required this.hours, required this.timeZone});

  /// `DateTime.monday` (1) to `DateTime.sunday` (7), as Dart numbers them.
  final int day;

  /// `HH:mm`.
  final String start;
  final int hours;
  final String timeZone;

  static const minHours = 1;

  /// `ServerPatchWindow.MaxHours` on the server.
  static const maxHours = 24;

  static const dayNames = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];

  /// The day's name, which is also what the server reads and sends.
  String get dayName => dayNames[day - 1];

  /// "Sunday 22:00 for 2 hours (Australia/Sydney)".
  String get label => '$dayName $start for $hours ${hours == 1 ? 'hour' : 'hours'} ($timeZone)';

  @override
  List<Object?> get props => [day, start, hours, timeZone];
}


/// One security tool on a device, as its agent last reported it. [provider] is a plain id such as
/// `crowdstrike_falcon`; [status] is `ok`, `stopped`, `missing`, `degraded` or `unknown`. [checkedUtc] is when the agent
/// ran the check (up to an hour old), not the vendor's own "last seen".
class SecurityTool {
  const SecurityTool({
    required this.provider,
    required this.status,
    this.statusReason,
    this.version,
    this.checkedUtc,
    this.installEnabled,
  });

  final String provider;
  final String status;
  final String? statusReason;
  final String? version;
  final DateTime? checkedUtc;

  /// Whether the device has its per-device install switch (the `security-agent-install-enabled` file): true allowed, false
  /// not allowed, null an older agent that did not say.
  final bool? installEnabled;
}
