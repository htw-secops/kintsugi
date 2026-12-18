import '../../core/network/api_client.dart';
import '../../core/network/json_reader.dart';
import '../../domain/entities/application.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/software_title.dart';
import '../../domain/repositories/repositories.dart';
import '../models/application_mapper.dart';
import '../models/software_mapper.dart';

/// Talks to `/api/admin/software` (`AdminSoftwareController`, `[RequireAdminSession]`).
///
/// Every call is documented to answer with the whole screen, `{titles, secrets}`. Each one still
/// falls back to a `GET` when the answer is not that shape — a `204` from a delete, say — because a
/// screen left showing the state from before a change it just made is worse than one extra round
/// trip.
class SoftwareRepositoryImpl implements SoftwareRepository {
  const SoftwareRepositoryImpl(this._api);

  final ApiClient _api;

  static const _base = '/api/admin/software';

  static String _title(String id) => '$_base/${Uri.encodeComponent(id)}';

  static String _secret(String name) => '$_base/secrets/${Uri.encodeComponent(name)}';

  Future<SoftwareOverview> _overviewOr(Object? raw) async =>
      isSoftwareOverviewJson(raw) ? softwareOverviewFromJson(raw as Map<String, dynamic>) : read();

  @override
  Future<SoftwareOverview> read() async =>
      softwareOverviewFromJson(await _api.getJson(_base) as Map<String, dynamic>);

  @override
  Future<SoftwareOverview> create(SoftwareTitleDraft draft) async =>
      _overviewOr(await _api.postJson(_base, body: draft.toJson()));

  @override
  Future<SoftwareOverview> update(
    String id, {
    required SoftwareMode mode,
    String? detectAs,
    required List<String> secretNames,
    bool waitForPrinters = false,
  }) async =>
      _overviewOr(await _api.putJson(
        _title(id),
        body: {
          'mode': mode.wireName,
          'detectAs': detectAs,
          'secretNames': secretNames,
          // Always sent: the server reads a missing one as false, so leaving it out would clear it.
          'waitForPrinters': waitForPrinters,
        },
      ));

  @override
  Future<SoftwareOverview> assign(
    String id, {
    required bool allHosts,
    required List<String> hostNames,
    required List<String> excludedHostNames,
  }) async =>
      _overviewOr(await _api.putJson(
        '${_title(id)}/assignment',
        // excludedHostNames is always sent: the assignment replaces what is stored, so leaving it out would clear it.
        body: {'allHosts': allHosts, 'hostNames': hostNames, 'excludedHostNames': excludedHostNames},
      ));

  @override
  Future<SoftwareRunNowResult> runNow(String id) async {
    final raw = await _api.postJson('${_title(id)}/run-now');
    return softwareRunNowResultFromJson(raw is Map<String, dynamic> ? raw : const {});
  }

  @override
  Future<List<HostSoftwareTitle>> forHost(String hostId) async =>
      listFromJson(await _api.getJson('$_base/hosts/${Uri.encodeComponent(hostId)}'), hostSoftwareTitleFromJson);

  @override
  Future<ForcedPatchRunResult> installOnHost(String id, String hostId) async {
    final raw = await _api.postJson('${_title(id)}/hosts/${Uri.encodeComponent(hostId)}/install');
    return forcedPatchRunResultFromJson(raw is Map<String, dynamic> ? raw : const {});
  }

  @override
  Future<SoftwareOverview> delete(String id) async => _overviewOr(await _api.deleteJson(_title(id)));

  @override
  Future<SoftwareOverview> setSecret(String name, String value) async =>
      _overviewOr(await _api.putJson(_secret(name), body: {'value': value}));

  @override
  Future<SoftwareOverview> deleteSecret(String name) async => _overviewOr(await _api.deleteJson(_secret(name)));

  @override
  Future<ProhibitPreview> prohibitPreview(String applicationName) async => prohibitPreviewFromJson(
        await _api.getJson('$_base/prohibit-preview?applicationName=${Uri.encodeQueryComponent(applicationName)}')
            as Map<String, dynamic>,
      );

  @override
  Future<SoftwareOverview> prohibit(String applicationName, String operatingSystem) async => _overviewOr(
        await _api.postJson('$_base/prohibit', body: {'applicationName': applicationName, 'operatingSystem': operatingSystem}),
      );
}
