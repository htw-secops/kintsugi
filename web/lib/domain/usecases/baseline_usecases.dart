import 'dart:convert';

import 'package:crypto/crypto.dart';

import '../entities/enums.dart';
import '../entities/baseline.dart';
import '../repositories/repositories.dart';

/// Every baseline with its compliance totals.
class GetBaselines {
  const GetBaselines(this._repository);

  final BaselineRepository _repository;

  Future<List<BaselineSummary>> call() => _repository.list();
}

/// One baseline: versions, per-item and per-host compliance.
class GetBaseline {
  const GetBaseline(this._repository);

  final BaselineRepository _repository;

  Future<BaselineDetail> call(String baselineId) => _repository.get(baselineId);
}

/// One host's item states and facts against a baseline.
class GetBaselineHost {
  const GetBaselineHost(this._repository);

  final BaselineRepository _repository;

  Future<BaselineHostDetail> call(String baselineId, String hostId) => _repository.host(baselineId, hostId);
}

/// The People view: one row per (host, signed-in Windows user, per-person item). [hostId] narrows it to
/// one host, for the baseline host page. The route has no per-host form, so that filter is applied here.
class GetBaselinePeople {
  const GetBaselinePeople(this._repository);

  final BaselineRepository _repository;

  Future<List<BaselinePersonRow>> call(String baselineId, {String? hostId}) async {
    final rows = await _repository.people(baselineId);
    return hostId == null ? rows : rows.where((r) => r.hostId == hostId).toList();
  }
}

/// Suggestions for the "Windows hosts with an installed application" picker. A blank query asks for
/// nothing, so a cleared box does not fetch the first 50 names in the fleet.
class SearchInstalledApplicationNames {
  const SearchInstalledApplicationNames(this._repository);

  final BaselineRepository _repository;

  Future<List<String>> call(String query) async {
    final trimmed = query.trim();
    return trimmed.isEmpty ? const [] : _repository.installedApplicationNames(trimmed);
  }
}

/// Creates a baseline, or adds a version to [baselineId] when one is given, from pasted JSON.
class ImportBaseline {
  const ImportBaseline(this._repository);

  final BaselineRepository _repository;

  /// Throws [FormatException] for text that is not a JSON object, before anything is sent. A new baseline is for
  /// [role], the side of the Baselines screen's switch it was imported on (IP-1141), whatever the pasted text says: the
  /// switch is what the administrator was looking at. A new version keeps its baseline's role.
  Future<void> call(String json, {String? baselineId, HostRole role = HostRole.endUserDevice}) async {
    final decoded = jsonDecode(json);
    if (decoded is! Map<String, dynamic>) {
      throw const FormatException('A baseline is a JSON object with "name" and "items".');
    }
    await (baselineId == null
        ? _repository.create({...decoded, 'role': role.wireName})
        : _repository.addVersion(baselineId, decoded));
  }
}

/// Signs a version over the bytes the reviewer was shown.
class SignBaselineVersion {
  const SignBaselineVersion(this._repository);

  final BaselineRepository _repository;

  /// The SHA-256 the server compares with `ScriptContentHash.Of` over the stored document: lowercase hex
  /// over UTF-8, the same rule as `InstructionsPanelBloc.scriptSha256`. Hashed here from the text this
  /// client received and displayed — never echoed from the server's own `documentSha256`, which would
  /// prove nothing about what was reviewed.
  static String documentSha256(String document) => sha256.convert(utf8.encode(document)).toString();

  Future<void> call(BaselineVersion version) => _repository.sign(version.id, documentSha256(version.document));
}

class AssignBaseline {
  const AssignBaseline(this._repository);

  final BaselineRepository _repository;

  /// A blank [applicationName] is sent as null, which clears that target.
  Future<void> call(
    String baselineId, {
    required bool allWindowsHosts,
    required List<String> hostNames,
    String? applicationName,
  }) =>
      _repository.assign(
        baselineId,
        allWindowsHosts: allWindowsHosts,
        hostNames: hostNames,
        applicationName: applicationName == null || applicationName.trim().isEmpty ? null : applicationName.trim(),
      );
}
