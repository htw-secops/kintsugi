import '../entities/enums.dart';
import '../entities/hardware_inventory.dart';
import '../entities/host.dart';
import '../entities/kev_findings.dart';
import '../entities/security_agent_install.dart';
import '../repositories/repositories.dart';

class GetHosts {
  const GetHosts(this._repository);

  final HostRepository _repository;

  Future<List<HostSummary>> call() => _repository.list();
}

/// Asks a host's agent to uninstall itself on its next check-in.
class RequestHostRemoval {
  const RequestHostRemoval(this._repository);

  final HostRepository _repository;

  Future<void> call(String id) => _repository.requestRemoval(id);
}

/// Fetches the full name and email of the person a host is assigned to.
///
/// The server records every call (an "assigned person revealed" line on the host's timeline with the
/// administrator's name), so it is called once, from the Reveal button, and never to pre-load.
class RevealAssignedPerson {
  const RevealAssignedPerson(this._repository);

  final HostRepository _repository;

  Future<AssignedPerson> call(String hostId) => _repository.assignedPerson(hostId);
}

/// Deletes the stored name and email of the person a host is assigned to (recorded on its timeline).
class ClearAssignedPerson {
  const ClearAssignedPerson(this._repository);

  final HostRepository _repository;

  Future<void> call(String hostId) => _repository.clearAssignedPerson(hostId);
}

/// Sets department, location or organization on the selected hosts.
class UpdateHostProfiles {
  const UpdateHostProfiles(this._repository);

  final HostRepository _repository;

  /// A null argument keeps what the host has; an empty string clears it. Returns hosts changed.
  Future<int> call({
    required List<String> hostIds,
    String? organization,
    String? department,
    String? location,
  }) =>
      _repository.updateProfiles(
        hostIds: hostIds,
        organization: organization,
        department: department,
        location: location,
      );
}

/// Puts a host in maintenance mode, or takes it out. The server gives a host in it no patch work.
class SetHostMaintenance {
  const SetHostMaintenance(this._repository);

  final HostRepository _repository;

  Future<void> start(String hostId, {DateTime? until, String? reason}) =>
      _repository.startMaintenance(hostId, until: until, reason: reason);

  Future<void> end(String hostId) => _repository.endMaintenance(hostId);
}

/// A server's patch mode and Do now (IP-1130). The Kintsugi server decides at each check-in whether the server may patch.
class ServerPatching {
  const ServerPatching(this._repository);

  final ServerPatchingRepository _repository;

  Future<void> setMode(String hostId, ServerPatchMode mode, {ServerPatchWindow? window}) =>
      _repository.setMode(hostId, mode, window: window);

  Future<void> doNow(String hostId) => _repository.requestRun(hostId);
}

/// Applies rows read from a Snipe-IT export, by serial number.
class ImportHostProfiles {
  const ImportHostProfiles(this._repository);

  final HostRepository _repository;

  Future<HostProfileImportResult> call(List<HostProfileImportRow> rows) => _repository.importProfiles(rows);
}

/// A device's open known-exploited findings, the fixing KB and the mismatch status. A read, so the panel loads it on open.
class GetHostKevFindings {
  const GetHostKevFindings(this._repository);

  final KevFindingRepository _repository;

  Future<HostKevFindings> call(String hostId) => _repository.forHost(hostId);
}

/// The Falcon summary screen's read: the last sync and what the held findings add up to.
class GetFalconSummary {
  const GetFalconSummary(this._repository);

  final KevFindingRepository _repository;

  Future<FalconSummary> call() => _repository.summary();
}

/// A device's security agent install attempts. A read, so the panel loads it on open.
class GetHostSecurityAgentInstalls {
  const GetHostSecurityAgentInstalls(this._repository);

  final SecurityAgentInstallRepository _repository;

  Future<List<SecurityAgentInstall>> call(String hostId) => _repository.forHost(hostId);
}

/// What a Windows PC is made of, for the host page's Hardware panel.
class GetHostHardware {
  const GetHostHardware(this._repository);

  final HostHardwareRepository _repository;

  Future<HostHardware> call(String hostId) => _repository.forHost(hostId);
}
