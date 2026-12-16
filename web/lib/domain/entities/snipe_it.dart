import 'package:equatable/equatable.dart';

/// Settings > Snipe-IT (IP-1136): this server's one Snipe-IT connection, the Windows PC asset sync's field map and
/// pickers, and its last run. Mirrors `SnipeItSettingsDto` by hand (`snipe_it_mapper.dart`). No token: [hasToken] says
/// only whether one is stored.
class SnipeItSettings extends Equatable {
  const SnipeItSettings({
    required this.url,
    required this.hasToken,
    required this.isConnected,
    required this.enabled,
    required this.dryRun,
    required this.allowNextRun,
    required this.laptopCategoryId,
    required this.desktopCategoryId,
    required this.tabletCategoryId,
    required this.fieldsetId,
    required this.fieldMap,
    required this.tabletPatterns,
    required this.facts,
    required this.lastRunUtc,
    required this.lastRun,
    this.monitorCategoryId,
    this.monitorFieldsetId,
    this.monitorStatusId,
    this.monitorTagPrefix,
    this.monitorUserColumn,
    this.officeNetworks = const [],
    this.officeAddressesSaved = false,
  });

  final String? url;
  final bool hasToken;
  final bool isConnected;
  final bool enabled;

  /// On by default: a dry run writes nothing and stores the plan.
  final bool dryRun;

  /// "Allow this run once" is armed: the next real run writes past the change breaker.
  final bool allowNextRun;

  /// The categories, tablet patterns and fieldset a new PC *model* gets: a matched PC whose model changed may need its
  /// model created. There is no status or tag setting for new PCs, because the sync never creates one (IP-1138).
  final int? laptopCategoryId;
  final int? desktopCategoryId;
  final int? tabletCategoryId;
  final int? fieldsetId;

  /// Fact key → the Snipe custom field's `db_column_name`.
  final Map<String, String> fieldMap;
  final List<String> tabletPatterns;

  /// What the server can send, in the order it lists them. The page shows these rather than a copy of its own.
  final List<SnipeItFact> facts;
  final DateTime? lastRunUtc;
  final SnipeItRunReport? lastRun;

  /// The monitor half (IP-1137): the category a monitor must be in (a serial in any other is skipped), the fieldset and
  /// status of new ones, the tag prefix (`<prefix>-<serial>`, no default) and the custom field for its last user.
  final int? monitorCategoryId;
  final int? monitorFieldsetId;
  final int? monitorStatusId;
  final String? monitorTagPrefix;
  final String? monitorUserColumn;

  /// Office LAN networks, each to the Snipe-IT location a monitor seen on it is checked out to. Longest prefix wins.
  final List<SnipeItOfficeNetwork> officeNetworks;

  /// Whether the Printers page holds any office internet address. With none, no PC is in an office.
  final bool officeAddressesSaved;

  @override
  List<Object?> get props => [
        url,
        hasToken,
        isConnected,
        enabled,
        dryRun,
        allowNextRun,
        laptopCategoryId,
        desktopCategoryId,
        tabletCategoryId,
        fieldsetId,
        fieldMap,
        tabletPatterns,
        facts,
        lastRunUtc,
        lastRun,
        monitorCategoryId,
        monitorFieldsetId,
        monitorStatusId,
        monitorTagPrefix,
        monitorUserColumn,
        officeNetworks,
        officeAddressesSaved,
      ];
}

/// One office network and its Snipe-IT location. Mirrors the server's `SnipeItOfficeNetwork`; [locationName] is only a
/// label, copied from Snipe's list when the location was picked.
class SnipeItOfficeNetwork extends Equatable {
  const SnipeItOfficeNetwork(this.network, this.locationId, [this.locationName]);

  final String network;
  final int locationId;
  final String? locationName;

  @override
  List<Object?> get props => [network, locationId, locationName];
}

/// What the server read from a bulk paste: the networks it took and every line it refused, with why.
class SnipeItOfficeNetworkPaste extends Equatable {
  const SnipeItOfficeNetworkPaste(this.networks, this.refused);

  final List<SnipeItOfficeNetwork> networks;
  final List<SnipeItRefusedLine> refused;

  @override
  List<Object?> get props => [networks, refused];
}

class SnipeItRefusedLine extends Equatable {
  const SnipeItRefusedLine(this.lineNumber, this.line, this.reason);

  final int lineNumber;
  final String line;
  final String reason;

  @override
  List<Object?> get props => [lineNumber, line, reason];
}

/// The monitor half of a run. Mirrors `SnipeItMonitorSummary`.
class SnipeItMonitorSummary extends Equatable {
  const SnipeItMonitorSummary({
    this.note,
    this.hostsInOffice = 0,
    this.hostsNotInOffice = 0,
    this.monitors = 0,
    this.matched = 0,
    this.created = 0,
    this.updated = 0,
    this.checkedOut = 0,
    this.unchanged = 0,
  });

  final String? note;
  final int hostsInOffice;
  final int hostsNotInOffice;
  final int monitors;
  final int matched;
  final int created;
  final int updated;
  final int checkedOut;
  final int unchanged;

  @override
  List<Object?> get props => [note, hostsInOffice, hostsNotInOffice, monitors, matched, created, updated, checkedOut, unchanged];
}

class SnipeItFact extends Equatable {
  const SnipeItFact(this.key, this.label);

  final String key;
  final String label;

  @override
  List<Object?> get props => [key, label];
}

/// What one run did, or in a dry run would have done. Mirrors `SnipeItRunReport`.
class SnipeItRunReport extends Equatable {
  const SnipeItRunReport({
    required this.atUtc,
    required this.dryRun,
    required this.succeeded,
    required this.error,
    required this.hosts,
    required this.matched,
    required this.notInSnipe,
    required this.updated,
    required this.unchanged,
    required this.failed,
    required this.breaker,
    required this.skipped,
    required this.failures,
    required this.warnings,
    required this.plan,
    required this.planTruncated,
    this.monitors,
    this.notInSnipeHosts = const [],
    this.statusCounts = const {},
    this.statusHosts = const [],
  });

  final DateTime? atUtc;
  final bool dryRun;
  final bool succeeded;
  final String? error;
  final int hosts;
  final int matched;

  /// Windows PCs whose serial is on no Snipe-IT asset (IP-1138). The sync never creates a PC: a technician records it
  /// with its sticker tag. [notInSnipeHosts] lists them, capped at 500, so this count can be larger.
  final int notInSnipe;
  final int updated;
  final int unchanged;
  final int failed;
  final SnipeItBreaker? breaker;
  final List<SnipeItSkip> skipped;
  final List<String> failures;
  final List<String> warnings;
  final List<SnipeItPlannedAsset> plan;
  final bool planTruncated;
  final SnipeItMonitorSummary? monitors;
  final List<SnipeItNotInSnipe> notInSnipeHosts;

  /// How many matched PCs sit on each Snipe-IT status label.
  final Map<String, int> statusCounts;

  /// Matched PCs whose status label is archived or undeployable (retired, lost, pending disposal...), capped at 500.
  final List<SnipeItHostStatus> statusHosts;

  @override
  List<Object?> get props => [
        atUtc,
        dryRun,
        succeeded,
        error,
        hosts,
        matched,
        notInSnipe,
        updated,
        unchanged,
        failed,
        breaker,
        skipped,
        failures,
        warnings,
        plan,
        planTruncated,
        monitors,
        notInSnipeHosts,
        statusCounts,
        statusHosts,
      ];
}

/// A matched PC and the Snipe-IT status label its asset carries. Mirrors `SnipeItHostStatus`.
class SnipeItHostStatus extends Equatable {
  const SnipeItHostStatus(this.hostname, this.serial, this.status, this.lastSeenUtc);

  final String hostname;
  final String serial;
  final String status;
  final DateTime? lastSeenUtc;

  @override
  List<Object?> get props => [hostname, serial, status, lastSeenUtc];
}

/// A Windows PC Snipe-IT has no asset for, with its last check-in. Mirrors `SnipeItNotInSnipe`.
class SnipeItNotInSnipe extends Equatable {
  const SnipeItNotInSnipe(this.hostname, this.serial, this.lastSeenUtc);

  final String hostname;
  final String serial;
  final DateTime? lastSeenUtc;

  @override
  List<Object?> get props => [hostname, serial, lastSeenUtc];
}

/// The change breaker's verdict: it trips past [limitPercent] of the [matched] assets changing, or of the [hosts] (PCs
/// and monitors in scope) having an asset created, or on any create when nothing matched. Only monitors are created.
class SnipeItBreaker extends Equatable {
  const SnipeItBreaker({
    required this.changed,
    required this.matched,
    required this.limitPercent,
    required this.tripped,
    required this.overridden,
    this.creating = 0,
    this.hosts = 0,
  });

  final int changed;
  final int matched;
  final int limitPercent;
  final bool tripped;
  final bool overridden;
  final int creating;
  final int hosts;

  @override
  List<Object?> get props => [changed, matched, limitPercent, tripped, overridden, creating, hosts];
}

/// A host, or one of its monitors ([kind] `monitor`, [serial] the monitor's), left alone.
class SnipeItSkip extends Equatable {
  const SnipeItSkip(this.hostname, this.serial, this.reason, [this.kind = 'pc']);

  final String hostname;
  final String serial;
  final String reason;
  final String kind;

  bool get isMonitor => kind == 'monitor';

  @override
  List<Object?> get props => [hostname, serial, reason, kind];
}

class SnipeItPlannedAsset extends Equatable {
  const SnipeItPlannedAsset({
    required this.hostname,
    required this.serial,
    required this.assetId,
    required this.action,
    required this.changes,
    this.kind = 'pc',
  });

  final String hostname;
  final String serial;
  final int? assetId;

  /// `update`, or `create` (monitors only: a PC is never created).
  final String action;
  final List<SnipeItFieldChange> changes;

  /// `pc`, or `monitor` for a monitor seen on [hostname], whose own serial is [serial].
  final String kind;

  bool get isMonitor => kind == 'monitor';

  @override
  List<Object?> get props => [hostname, serial, assetId, action, changes, kind];
}

class SnipeItFieldChange extends Equatable {
  const SnipeItFieldChange(this.field, this.oldValue, this.newValue);

  final String field;
  final String? oldValue;
  final String? newValue;

  @override
  List<Object?> get props => [field, oldValue, newValue];
}

/// The pickers' choices, read live from Snipe-IT through the stored connection. Mirrors `SnipeItOptionsDto`.
class SnipeItOptions extends Equatable {
  const SnipeItOptions({
    required this.fields,
    required this.statusLabels,
    required this.categories,
    required this.fieldsets,
    this.locations = const [],
  });

  final List<SnipeItCustomField> fields;
  final List<SnipeItChoice> statusLabels;
  final List<SnipeItChoice> categories;
  final List<SnipeItChoice> fieldsets;
  final List<SnipeItChoice> locations;

  @override
  List<Object?> get props => [fields, statusLabels, categories, fieldsets, locations];
}

class SnipeItChoice extends Equatable {
  const SnipeItChoice(this.id, this.name);

  final int id;
  final String name;

  @override
  List<Object?> get props => [id, name];
}

/// A custom field. [dbColumnName] is what the field map stores (Snipe's `db_column_name`, not `db_column`).
class SnipeItCustomField extends Equatable {
  const SnipeItCustomField(this.id, this.name, this.dbColumnName);

  final int id;
  final String name;
  final String dbColumnName;

  @override
  List<Object?> get props => [id, name, dbColumnName];
}

/// The sync running now, in memory on the server. Mirrors `SnipeItSyncStatusDto`.
class SnipeItSyncStatus extends Equatable {
  const SnipeItSyncStatus({required this.running, this.startedUtc, this.completedUtc, this.message});

  const SnipeItSyncStatus.unknown()
      : running = false,
        startedUtc = null,
        completedUtc = null,
        message = null;

  final bool running;
  final DateTime? startedUtc;
  final DateTime? completedUtc;
  final String? message;

  @override
  List<Object?> get props => [running, startedUtc, completedUtc, message];
}

/// What the page saves. A null or blank [token] keeps the stored one: the page was never given it.
class SnipeItSettingsUpdate extends Equatable {
  const SnipeItSettingsUpdate({
    required this.url,
    required this.token,
    required this.enabled,
    required this.dryRun,
    required this.laptopCategoryId,
    required this.desktopCategoryId,
    required this.tabletCategoryId,
    required this.fieldsetId,
    required this.fieldMap,
    required this.tabletPatterns,
    this.monitorCategoryId,
    this.monitorFieldsetId,
    this.monitorStatusId,
    this.monitorTagPrefix,
    this.monitorUserColumn,
    this.officeNetworks = const [],
  });

  final String? url;
  final String? token;
  final bool enabled;
  final bool dryRun;
  final int? laptopCategoryId;
  final int? desktopCategoryId;
  final int? tabletCategoryId;
  final int? fieldsetId;
  final Map<String, String> fieldMap;
  final List<String> tabletPatterns;
  final int? monitorCategoryId;
  final int? monitorFieldsetId;
  final int? monitorStatusId;
  final String? monitorTagPrefix;
  final String? monitorUserColumn;

  /// The whole table: the server replaces the list with it.
  final List<SnipeItOfficeNetwork> officeNetworks;

  // The token is left out on purpose: props end up in logs and test failure output.
  @override
  List<Object?> get props => [
        url,
        enabled,
        dryRun,
        laptopCategoryId,
        desktopCategoryId,
        tabletCategoryId,
        fieldsetId,
        fieldMap,
        tabletPatterns,
        monitorCategoryId,
        monitorFieldsetId,
        monitorStatusId,
        monitorTagPrefix,
        monitorUserColumn,
        officeNetworks,
      ];
}
