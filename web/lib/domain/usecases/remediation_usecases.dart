import '../entities/remediation.dart';
import '../repositories/repositories.dart';

/// The remediation tasks, worst first, with what administrators did to them.
class GetRemediation {
  const GetRemediation(this._repository);

  final RemediationRepository _repository;

  Future<List<RemediationTask>> call() => _repository.read();
}

/// Start a task, mark it done, or reopen it: [action] is `start`, `done` or `reopen`.
class SetRemediationStatus {
  const SetRemediationStatus(this._repository);

  final RemediationRepository _repository;

  Future<void> call(RemediationTask task, String action) => _repository.setStatus(task, action);
}
