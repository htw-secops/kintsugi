import '../entities/snipe_it.dart';
import '../repositories/snipe_it_repository.dart';

/// Settings > Snipe-IT's use cases (IP-1136), one per action, as the other settings screens have them.
class GetSnipeItSettings {
  const GetSnipeItSettings(this._repository);

  final SnipeItSettingsRepository _repository;

  Future<SnipeItSettings> call() => _repository.read();
}

class UpdateSnipeItSettings {
  const UpdateSnipeItSettings(this._repository);

  final SnipeItSettingsRepository _repository;

  Future<SnipeItSettings> call(SnipeItSettingsUpdate update) => _repository.update(update);
}

class GetSnipeItOptions {
  const GetSnipeItOptions(this._repository);

  final SnipeItSettingsRepository _repository;

  Future<SnipeItOptions> call() => _repository.options();
}

class AllowNextSnipeItRun {
  const AllowNextSnipeItRun(this._repository);

  final SnipeItSettingsRepository _repository;

  Future<SnipeItSettings> call() => _repository.allowNextRun();
}

class StartSnipeItSync {
  const StartSnipeItSync(this._repository);

  final SnipeItSettingsRepository _repository;

  Future<SnipeItSyncStatus> call() => _repository.startSync();
}

class GetSnipeItSyncStatus {
  const GetSnipeItSyncStatus(this._repository);

  final SnipeItSettingsRepository _repository;

  Future<SnipeItSyncStatus> call() => _repository.syncStatus();
}

class ParseSnipeItOfficeNetworks {
  const ParseSnipeItOfficeNetworks(this._repository);

  final SnipeItSettingsRepository _repository;

  Future<SnipeItOfficeNetworkPaste> call(String text) => _repository.parseOfficeNetworks(text);
}
