import '../entities/agent_package.dart';
import '../entities/windows_repair_media.dart';
import '../repositories/repositories.dart';

class GetClientsView {
  const GetClientsView(this._repository);

  final AgentPackageRepository _repository;

  Future<ClientsView> call() => _repository.view();
}

/// Publishes whatever the upstream repository has that this server does not.
class RefreshClients {
  const RefreshClients(this._repository);

  final AgentPackageRepository _repository;

  Future<ClientsView> call() => _repository.refresh();
}

/// The Windows deployment script for CrowdStrike, rendered by the server with this build's
/// checksum, this server's address and the current enrollment token already in it.
class GetWindowsBootstrapScript {
  const GetWindowsBootstrapScript(this._repository);

  final AgentPackageRepository _repository;

  Future<WindowsBootstrapScript> call() => _repository.windowsBootstrapScript();
}

/// The Windows repair media on offer, and the download queued, running or last failed.
class GetWindowsRepairMedia {
  const GetWindowsRepairMedia(this._repository);

  final WindowsRepairMediaRepository _repository;

  Future<WindowsRepairMediaStatus> call() => _repository.status();
}

/// Asks the server to mirror one of Microsoft's Windows 11 ISOs. This is the administrator's
/// approval: the server signs what is given here and offers the ISO only if it hashes to it.
class RequestWindowsRepairMedia {
  const RequestWindowsRepairMedia(this._repository);

  final WindowsRepairMediaRepository _repository;

  Future<WindowsRepairMediaJob> call({
    required String downloadUrl,
    required String sha256,
    required int build,
    required String language,
  }) =>
      _repository.request(downloadUrl: downloadUrl, sha256: sha256, build: build, language: language);
}
