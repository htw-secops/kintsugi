import '../entities/falcon_settings.dart';
import '../repositories/repositories.dart';

class GetFalconSettings {
  const GetFalconSettings(this._repository);

  final FalconSettingsRepository _repository;

  Future<FalconSettings> call() => _repository.read();
}

class UpdateFalconSettings {
  const UpdateFalconSettings(this._repository);

  final FalconSettingsRepository _repository;

  /// A blank [clientSecret] keeps the stored one; [clearClientSecret] removes it.
  Future<FalconSettings> call({
    required bool enabled,
    required String clientId,
    required String clientSecret,
    required bool clearClientSecret,
  }) =>
      _repository.update(
        enabled: enabled,
        clientId: clientId,
        clientSecret: clientSecret,
        clearClientSecret: clearClientSecret,
      );
}

/// Runs the sync now instead of waiting for the hourly one.
class SyncFalconNow {
  const SyncFalconNow(this._repository);

  final FalconSettingsRepository _repository;

  Future<FalconSettings> call() => _repository.syncNow();
}
