import '../entities/host_activity.dart';
import '../entities/update_history.dart';
import '../repositories/repositories.dart';

/// One host's timeline, pending updates and open failures.
class GetHostActivity {
  const GetHostActivity(this._repository);

  final HostActivityRepository _repository;

  Future<HostActivity> call(String hostId) => _repository.get(hostId);
}

/// Sets how many months of host activity are kept. Returns what the server stored.
class SetHostActivityRetention {
  const SetHostActivityRetention(this._repository);

  final HostActivityRepository _repository;

  Future<int> call(int months) => _repository.setRetention(months);
}

/// One Windows host's own Windows Update history, as its agent last sent it.
class GetUpdateHistory {
  const GetUpdateHistory(this._repository);

  final UpdateHistoryRepository _repository;

  Future<UpdateHistory> call(String hostId) => _repository.get(hostId);
}
