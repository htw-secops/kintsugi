import '../entities/application.dart';
import '../entities/enums.dart';
import '../entities/software_title.dart';
import '../repositories/repositories.dart';

/// Every software title with its counts, and every script secret (names only).
class GetSoftware {
  const GetSoftware(this._repository);

  final SoftwareRepository _repository;

  Future<SoftwareOverview> call() => _repository.read();
}

/// Adds a title: a package-manager id, or a custom title whose script is researched or written on
/// this screen.
class AddSoftwareTitle {
  const AddSoftwareTitle(this._repository);

  final SoftwareRepository _repository;

  Future<SoftwareOverview> call(SoftwareTitleDraft draft) => _repository.create(draft);
}

/// Changes what a title wants and what it needs. Name, source and id are fixed once added.
class UpdateSoftwareTitle {
  const UpdateSoftwareTitle(this._repository);

  final SoftwareRepository _repository;

  Future<SoftwareOverview> call(
    String id, {
    required SoftwareMode mode,
    String? detectAs,
    required List<String> secretNames,
    bool waitForPrinters = false,
  }) =>
      _repository.update(id, mode: mode, detectAs: detectAs, secretNames: secretNames, waitForPrinters: waitForPrinters);
}

/// Every host of the title's operating system, a list of host names, or both.
class AssignSoftwareTitle {
  const AssignSoftwareTitle(this._repository);

  final SoftwareRepository _repository;

  Future<SoftwareOverview> call(
    String id, {
    required bool allHosts,
    required List<String> hostNames,
    List<String> excludedHostNames = const [],
  }) =>
      _repository.assign(id, allHosts: allHosts, hostNames: hostNames, excludedHostNames: excludedHostNames);
}

/// Asks every host still pending on a title to act within the minute rather than at its next
/// hourly check-in — a forced run, the same mechanism as the Applications screen's "Patch now".
class RunSoftwareTitleNow {
  const RunSoftwareTitleNow(this._repository);

  final SoftwareRepository _repository;

  Future<SoftwareRunNowResult> call(String id) => _repository.runNow(id);
}

/// The titles the host page's Install software dialog lists for one host.
class GetHostSoftware {
  const GetHostSoftware(this._repository);

  final SoftwareRepository _repository;

  Future<List<HostSoftwareTitle>> call(String hostId) => _repository.forHost(hostId);
}

/// Installs one title on one host within the minute, assigned or not and Self-service included.
class InstallSoftwareOnHost {
  const InstallSoftwareOnHost(this._repository);

  final SoftwareRepository _repository;

  Future<ForcedPatchRunResult> call(String id, String hostId) => _repository.installOnHost(id, hostId);
}

/// Stops acting on a title. Removes nothing already installed.
class DeleteSoftwareTitle {
  const DeleteSoftwareTitle(this._repository);

  final SoftwareRepository _repository;

  Future<SoftwareOverview> call(String id) => _repository.delete(id);
}

/// Sets or replaces a secret's value. Write-only: nothing that comes back carries the value.
class SetScriptSecret {
  const SetScriptSecret(this._repository);

  final SoftwareRepository _repository;

  Future<SoftwareOverview> call(String name, String value) => _repository.setSecret(name, value);
}

/// Deletes a secret. The server refuses while a title still names it.
class DeleteScriptSecret {
  const DeleteScriptSecret(this._repository);

  final SoftwareRepository _repository;

  Future<SoftwareOverview> call(String name) => _repository.deleteSecret(name);
}

/// What the Applications screen's Prohibit button would do for one application, or why it may not.
class GetProhibitPreview {
  const GetProhibitPreview(this._repository);

  final SoftwareRepository _repository;

  Future<ProhibitPreview> call(String applicationName) => _repository.prohibitPreview(applicationName);
}

/// Prohibits an application on one OS: a Prohibited title assigned to every end-user host there.
class ProhibitApplication {
  const ProhibitApplication(this._repository);

  final SoftwareRepository _repository;

  Future<SoftwareOverview> call(String applicationName, String operatingSystem) =>
      _repository.prohibit(applicationName, operatingSystem);
}
