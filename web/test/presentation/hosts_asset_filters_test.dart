import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/router/app_router.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/host_usecases.dart';
import 'package:kintsugi_web/presentation/hosts/hosts_bloc.dart';
import 'package:kintsugi_web/presentation/hosts/hosts_filters.dart';

import 'hosts_filters_test.dart' show host, names;

/// [host] with an asset-register record, or none.
HostSummary withAsset(String name, {String? site, String? type, String? status, String? serial}) {
  final h = host(name, serial: serial);
  return HostSummary(
    id: h.id,
    hostname: h.hostname,
    serialNumber: h.serialNumber,
    operatingSystem: h.operatingSystem,
    ipAddress: h.ipAddress,
    status: h.status,
    lastSeenUtc: h.lastSeenUtc,
    agentVersion: h.agentVersion,
    operatingSystemUpdateAvailable: h.operatingSystemUpdateAvailable,
    operatingSystemLatestVersion: h.operatingSystemLatestVersion,
    appUpdatesAvailableCount: h.appUpdatesAvailableCount,
    unpatchedCveCount: h.unpatchedCveCount,
    patchedCveCount: h.patchedCveCount,
    removalRequested: h.removalRequested,
    asset: HostAsset(site: site, deviceType: type, status: status),
  );
}

class _Hosts implements HostRepository {
  _Hosts(this.hosts);

  final List<HostSummary> hosts;

  @override
  Future<List<HostSummary>> list() async => hosts;

  @override
  dynamic noSuchMethod(Invocation invocation) => throw UnimplementedError();
}

/// The asset register's three fields in "+ Add filter": Site, Device type and Asset status. Their values
/// come from the hosts loaded, and a host the register does not list matches only while the field is
/// not filtering.
void main() {
  final hosts = [
    withAsset('a', site: 'North', type: 'Admin Laptop', status: 'In Use'),
    withAsset('b', site: 'South', type: 'Admin Laptop', status: 'In Stock'),
    withAsset('c', site: 'North', type: 'Desktop', status: 'In Use'),
    // Listed by the register, with no site recorded.
    withAsset('d', type: 'Desktop'),
    // Not listed by the register at all.
    host('e'),
  ];

  List<String> run(HostFilters filters) => names(hosts.where((h) => filters.matches(h)));

  test('each asset field reads its value off the asset', () {
    expect(HostFilterField.site.valueOf(hosts[0]), 'North');
    expect(HostFilterField.deviceType.valueOf(hosts[0]), 'Admin Laptop');
    expect(HostFilterField.assetStatus.valueOf(hosts[1]), 'In Stock');
    expect(HostFilterField.site.valueOf(hosts[4]), hostNotSet);
    expect([for (final f in HostFilterField.values) if (f.isAsset) f],
        [HostFilterField.site, HostFilterField.deviceType, HostFilterField.assetStatus]);
  });

  test('the options are the values present, by count, with no "Not set"', () {
    expect(countHostValues(HostFilterField.site, hosts).map((e) => '${e.key}=${e.value}'), ['North=2', 'South=1']);
    expect(countHostValues(HostFilterField.deviceType, hosts).map((e) => '${e.key}=${e.value}'),
        ['Admin Laptop=2', 'Desktop=2']);
    expect(countHostValues(HostFilterField.assetStatus, hosts).map((e) => '${e.key}=${e.value}'),
        ['In Use=2', 'In Stock=1']);
  });

  test('a chosen value leaves only hosts that have it; a host with no asset matches only "any"', () {
    expect(run(const HostFilters()), ['a', 'b', 'c', 'd', 'e']);
    expect(run(const HostFilters().withValues(HostFilterField.site, {'North'})), ['a', 'c']);
    expect(run(const HostFilters().withValues(HostFilterField.deviceType, {'Desktop'})), ['c', 'd']);
    expect(run(const HostFilters().withValues(HostFilterField.assetStatus, {'In Use', 'In Stock'})), ['a', 'b', 'c']);
    // AND across fields, as everywhere else.
    expect(
      run(const HostFilters()
          .withValues(HostFilterField.site, {'North'})
          .withValues(HostFilterField.deviceType, {'Desktop'})),
      ['c'],
    );
  });

  test('a link can name one value of each, and a blank one is ignored', () {
    final filters = hostFiltersFromQuery({'site': 'North', 'deviceType': ' Admin Laptop ', 'assetStatus': ''});
    expect(filters.valuesOf(HostFilterField.site), {'North'});
    expect(filters.valuesOf(HostFilterField.deviceType), {'Admin Laptop'});
    expect(filters.isActive(HostFilterField.assetStatus), isFalse);
  });

  group('the Hosts bloc', () {
    Future<HostsBloc> loaded({String initialSearch = ''}) async {
      final repo = _Hosts([
        ...hosts,
        withAsset('f', serial: 'ABC123', site: 'South'),
        withAsset('g', serial: 'XYZ999', site: 'South'),
      ]);
      final bloc = HostsBloc(
        getHosts: GetHosts(repo),
        requestHostRemoval: RequestHostRemoval(repo),
        updateHostProfiles: UpdateHostProfiles(repo),
        initialSearch: initialSearch,
      )..add(const HostsRequested());
      addTearDown(bloc.close);
      await bloc.stream.firstWhere((s) => !s.loading);
      return bloc;
    }

    test('filters by the asset fields it is sent', () async {
      final bloc = await loaded();
      bloc.add(const HostsFilterValuesSet(HostFilterField.site, {'South'}));
      await bloc.stream.first;
      expect(names(bloc.state.visibleHosts), ['b', 'f', 'g']);
    });

    test('opens on the search a link gives it, matching the serial whatever its case and spacing', () async {
      final bloc = await loaded(initialSearch: ' abc123 ');
      expect(bloc.state.search, ' abc123 ');
      expect(names(bloc.state.visibleHosts), ['f']);
    });

    test('the deep link is /hosts?search=<serial>', () {
      expect(Routes.hostsSearch('ABC123'), '/hosts?search=ABC123');
      expect(Uri.parse(Routes.hostsSearch('A B/1')).queryParameters['search'], 'A B/1');
    });
  });
}
