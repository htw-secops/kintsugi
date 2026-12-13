import '../entities/snipe_it.dart';

/// Settings > Snipe-IT: `/api/admin/snipe-it-settings` and the routes under it (IP-1136). Its own file rather than a
/// section of `repositories.dart`, as `HostHardwareRepository` is its own interface: one screen's worth.
abstract interface class SnipeItSettingsRepository {
  Future<SnipeItSettings> read();

  Future<SnipeItSettings> update(SnipeItSettingsUpdate update);

  /// Snipe's fields, status labels, categories and fieldsets, read live through the saved connection.
  Future<SnipeItOptions> options();

  /// "Allow this run once": the next real run writes past the change breaker.
  Future<SnipeItSettings> allowNextRun();

  /// Starts a run. A 409 (one already running) is an `ApiException`.
  Future<SnipeItSyncStatus> startSync();

  Future<SnipeItSyncStatus> syncStatus();

  /// Reads a bulk paste of `network = location id` lines (IP-1137). Saves nothing.
  Future<SnipeItOfficeNetworkPaste> parseOfficeNetworks(String text);
}
