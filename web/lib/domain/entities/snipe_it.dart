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
    required this.autoIncrementTags,
    required this.newAssetStatusId,
    required this.laptopCategoryId,
    required this.desktopCategoryId,
    required this.tabletCategoryId,
    required this.fieldsetId,
    required this.fieldMap,
    required this.tabletPatterns,
    required this.facts,
    required this.lastRunUtc,
    required this.lastRun,
  });

  final String? url;
  final bool hasToken;
  final bool isConnected;
  final bool enabled;

  /// On by default: a dry run writes nothing and stores the plan.
  final bool dryRun;

  /// "Allow this run once" is armed: the next real run writes past the change breaker.
  final bool allowNextRun;
  final bool autoIncrementTags;
  final int? newAssetStatusId;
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

  @override
  List<Object?> get props => [
        url,
        hasToken,
        isConnected,
        enabled,
        dryRun,
        allowNextRun,
        autoIncrementTags,
        newAssetStatusId,
        laptopCategoryId,
        desktopCategoryId,
        tabletCategoryId,
        fieldsetId,
        fieldMap,
        tabletPatterns,
        facts,
        lastRunUtc,
        lastRun,
      ];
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
    required this.created,
    required this.updated,
    required this.unchanged,
    required this.failed,
    required this.breaker,
    required this.skipped,
    required this.failures,
    required this.warnings,
    required this.plan,
    required this.planTruncated,
  });

  final DateTime? atUtc;
  final bool dryRun;
  final bool succeeded;
  final String? error;
  final int hosts;
  final int matched;
  final int created;
  final int updated;
  final int unchanged;
  final int failed;
  final SnipeItBreaker? breaker;
  final List<SnipeItSkip> skipped;
  final List<String> failures;
  final List<String> warnings;
  final List<SnipeItPlannedAsset> plan;
  final bool planTruncated;

  @override
  List<Object?> get props => [
        atUtc,
        dryRun,
        succeeded,
        error,
        hosts,
        matched,
        created,
        updated,
        unchanged,
        failed,
        breaker,
        skipped,
        failures,
        warnings,
        plan,
        planTruncated,
      ];
}

/// The change breaker's verdict: it trips past [limitPercent] of the [matched] assets changing, or of the [hosts]
/// having an asset created, or on any create when nothing matched.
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

class SnipeItSkip extends Equatable {
  const SnipeItSkip(this.hostname, this.serial, this.reason);

  final String hostname;
  final String serial;
  final String reason;

  @override
  List<Object?> get props => [hostname, serial, reason];
}

class SnipeItPlannedAsset extends Equatable {
  const SnipeItPlannedAsset({
    required this.hostname,
    required this.serial,
    required this.assetId,
    required this.action,
    required this.changes,
  });

  final String hostname;
  final String serial;
  final int? assetId;

  /// `update` or `create`.
  final String action;
  final List<SnipeItFieldChange> changes;

  @override
  List<Object?> get props => [hostname, serial, assetId, action, changes];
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
  });

  final List<SnipeItCustomField> fields;
  final List<SnipeItChoice> statusLabels;
  final List<SnipeItChoice> categories;
  final List<SnipeItChoice> fieldsets;

  @override
  List<Object?> get props => [fields, statusLabels, categories, fieldsets];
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
    required this.autoIncrementTags,
    required this.newAssetStatusId,
    required this.laptopCategoryId,
    required this.desktopCategoryId,
    required this.tabletCategoryId,
    required this.fieldsetId,
    required this.fieldMap,
    required this.tabletPatterns,
  });

  final String? url;
  final String? token;
  final bool enabled;
  final bool dryRun;
  final bool autoIncrementTags;
  final int? newAssetStatusId;
  final int? laptopCategoryId;
  final int? desktopCategoryId;
  final int? tabletCategoryId;
  final int? fieldsetId;
  final Map<String, String> fieldMap;
  final List<String> tabletPatterns;

  // The token is left out on purpose: props end up in logs and test failure output.
  @override
  List<Object?> get props => [
        url,
        enabled,
        dryRun,
        autoIncrementTags,
        newAssetStatusId,
        laptopCategoryId,
        desktopCategoryId,
        tabletCategoryId,
        fieldsetId,
        fieldMap,
        tabletPatterns,
      ];
}
