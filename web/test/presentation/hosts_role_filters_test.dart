import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/widgets/kintsugi_table.dart';
import 'package:kintsugi_web/data/models/host_mapper.dart';
import 'package:kintsugi_web/data/models/patch_failure_mapper.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/domain/entities/patch_failure.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/host_usecases.dart';
import 'package:kintsugi_web/presentation/hosts/hosts_bloc.dart';
import 'package:kintsugi_web/presentation/hosts/hosts_filters.dart';
import 'package:kintsugi_web/presentation/patch_health/patch_health_model.dart';

/// Two end-user devices and two servers, chosen so every figure would come out different if the other side's
/// hosts leaked into it: a Windows host and a Linux host on each side, one Problem on each side, one agent
/// behind on each side, and a department only on the end-user side.
final _fleet = [
  hostFromJson({
    'id': 'laptop', 'hostname': 'laptop-01', 'serialNumber': 'L1', 'status': 1,
    'operatingSystem': 'Windows 11 Pro', 'department': 'Finance', 'health': 'Problem',
    'agentUpdateState': 'Behind',
  }),
  hostFromJson({
    'id': 'desktop', 'hostname': 'desktop-01', 'serialNumber': 'D1', 'status': 1,
    'operatingSystem': 'Ubuntu 24.04', 'health': 'Healthy',
  }),
  hostFromJson({
    'id': 'winsrv', 'hostname': 'winsrv-01', 'serialNumber': 'W1', 'status': 1, 'role': 'Server',
    'operatingSystem': 'Windows Server 2022', 'health': 'Problem', 'agentUpdateState': 'NotUpdating',
  }),
  hostFromJson({
    'id': 'linsrv', 'hostname': 'linsrv-01', 'serialNumber': 'S1', 'status': 1, 'role': 'Server',
    'operatingSystem': 'Debian 12', 'health': 'Pending',
  }),
];

List<String> _names(Iterable<HostSummary> hosts) => [for (final h in hosts) h.hostname]..sort();

class _Hosts implements HostRepository {
  @override
  Future<List<HostSummary>> list() async => _fleet;

  @override
  dynamic noSuchMethod(Invocation invocation) => throw UnimplementedError();
}

void main() {
  test('the Hosts tiles leave out IT stock waiting for a wipe or disposal, but the list still shows it (IP-1343)', () {
    final stock = hostFromJson({
      'id': 'wipe', 'hostname': 'wipe-01', 'serialNumber': 'X1', 'status': 1, 'operatingSystem': 'Windows 11 Pro',
      'health': 'Problem', 'membership': 'stockRetiring',
    });
    final state = const HostsState(hosts: []).copyWith(hosts: [..._fleet, stock]);

    expect(_names(state.visibleHosts), ['desktop-01', 'laptop-01', 'wipe-01']);
    expect(state.countIn(HostHealthState.problem), 1);
    expect(state.withoutPlace, 2); // laptop-01 and desktop-01 lack a department or location; wipe-01 would be a third
  });

  group('within the End-user devices side', () {
    const state = HostsState(hosts: []);
    final side = state.copyWith(hosts: _fleet);

    test('lists, searches and counts end-user devices only', () {
      expect(_names(side.sideHosts), ['desktop-01', 'laptop-01']);
      expect(_names(side.visibleHosts), ['desktop-01', 'laptop-01']);
      // "01" is in every hostname; the search still finds only this side's.
      expect(_names(side.copyWith(search: '01').visibleHosts), ['desktop-01', 'laptop-01']);
      expect(side.countIn(HostHealthState.problem), 1);
      expect(side.countIn(HostHealthState.pending), 0);
      expect(side.behindCount, 1);
      expect(side.stuckCount, 0);
    });

    test('a filter and the bars stay on the side', () {
      final windows = side.copyWith(filters: const HostFilters().withValues(HostFilterField.system, {'Windows'}));
      expect(_names(windows.visibleHosts), ['laptop-01']);

      final bySystem = side.copyWith(groupBy: HostGroupBy.system);
      expect({for (final g in bySystem.groups) g.key: g.total}, {'Windows': 1, 'Linux': 1});
    });

    test('the agent filter lists the hosts the banner counted, on this side', () {
      expect(_names(side.copyWith(agentFilter: 'behind').visibleHosts), ['laptop-01']);
    });
  });

  group('within the Servers side', () {
    final side = HostsState(hosts: _fleet, role: HostRole.server, groupBy: HostGroupBy.system);

    test('lists, searches and counts servers only', () {
      expect(_names(side.sideHosts), ['linsrv-01', 'winsrv-01']);
      expect(_names(side.copyWith(search: '01').visibleHosts), ['linsrv-01', 'winsrv-01']);
      expect(side.copyWith(search: 'laptop').visibleHosts, isEmpty);
      expect(side.countIn(HostHealthState.problem), 1);
      expect(side.countIn(HostHealthState.pending), 1);
      expect(side.behindCount, 1);
      expect(side.stuckCount, 1);
      expect(side.countOf(HostRole.server), 2);
      expect(side.countOf(HostRole.endUserDevice), 2);
    });

    test('a filter and the bars stay on the side', () {
      final problem = side.copyWith(filters: const HostFilters().withValues(HostFilterField.health, {'Problem'}));
      expect(_names(problem.visibleHosts), ['winsrv-01']);
      expect({for (final g in side.groups) g.key: g.total}, {'Windows': 1, 'Linux': 1});
    });

    test('sorts within the side', () {
      final byName = side.copyWith(sort: const TableSort(HostSortKey.hostname));
      expect([for (final h in byName.visibleHosts) h.hostname], ['linsrv-01', 'winsrv-01']);
      final reversed = side.copyWith(sort: const TableSort(HostSortKey.hostname).toggled());
      expect([for (final h in reversed.visibleHosts) h.hostname], ['winsrv-01', 'linsrv-01']);
    });

    test('offers no department, location or organisation filter or grouping', () {
      for (final field in [
        HostFilterField.department,
        HostFilterField.location,
        HostFilterField.organization,
        HostFilterField.departmentSet,
        HostFilterField.locationSet,
      ]) {
        expect(field.appliesTo(HostRole.server), isFalse, reason: field.name);
        expect(field.appliesTo(HostRole.endUserDevice), isTrue, reason: field.name);
      }
      expect(HostFilterField.system.appliesTo(HostRole.server), isTrue);
      expect([for (final g in HostGroupBy.values) if (g.appliesTo(HostRole.server)) g],
          [HostGroupBy.system, HostGroupBy.model]);
    });
  });

  group('the query', () {
    test('?role=servers is the Servers view, and anything else is End-user devices', () {
      expect(hostRoleFromQuery({'role': 'servers'}), HostRole.server);
      expect(hostRoleFromQuery({}), HostRole.endUserDevice);
      expect(hostRoleFromQuery({'role': 'Server'}), HostRole.endUserDevice);
      expect(hostRoleFromQuery({'role': 'nonsense'}), HostRole.endUserDevice);
    });

    test('the route key leaves role out, and keeps everything else', () {
      expect(hostsRouteKey({'role': 'servers'}), '');
      expect(hostsRouteKey({'role': 'servers', 'search': 'W1'}), 'search=W1');
    });

    test('a link\'s filters are kept on Servers except the ones it does not offer', () {
      final filters = const HostFilters()
          .withValues(HostFilterField.health, {'Problem'})
          .withValues(HostFilterField.department, {'Finance'});
      expect(filters.forRole(HostRole.server).activeFields, [HostFilterField.health]);
      expect(filters.forRole(HostRole.endUserDevice), filters);
    });
  });

  group('the switch in the bloc', () {
    HostsBloc bloc({HostRole role = HostRole.endUserDevice, HostFilters filters = const HostFilters()}) => HostsBloc(
          getHosts: GetHosts(_Hosts()),
          requestHostRemoval: RequestHostRemoval(_Hosts()),
          updateHostProfiles: UpdateHostProfiles(_Hosts()),
          initialRole: role,
          initialFilters: filters,
        );

    test('opens on End-user devices, grouping by department', () async {
      final b = bloc();
      expect(b.state.role, HostRole.endUserDevice);
      expect(b.state.groupBy, HostGroupBy.department);
      await b.close();
    });

    test('opened on Servers groups by system and drops a department filter from the link', () async {
      final b = bloc(
        role: HostRole.server,
        filters: const HostFilters().withValues(HostFilterField.department, {'Finance'}),
      );
      expect(b.state.role, HostRole.server);
      expect(b.state.groupBy, HostGroupBy.system);
      expect(b.state.filters.isEmpty, isTrue);
      await b.close();
    });

    test('a flip keeps the search and the filters the other side offers, and drops the rest and the ticks', () async {
      final b = bloc()
        ..add(const HostsRequested())
        ..add(const HostsSearchChanged('01'))
        ..add(const HostsFilterValuesSet(HostFilterField.department, {'Finance'}))
        ..add(const HostsFilterValuesSet(HostFilterField.system, {'Windows', 'Linux'}))
        ..add(const HostsSelectionToggled('laptop'))
        ..add(const HostsRoleChanged(HostRole.server));
      await b.stream.firstWhere((s) => s.role == HostRole.server);

      expect(b.state.search, '01');
      expect(b.state.filters.activeFields, [HostFilterField.system], reason: 'no department on a server');
      expect(b.state.selectedIds, isEmpty);
      expect(b.state.groupBy, HostGroupBy.system, reason: 'there is no department to group servers by');
      expect(_names(b.state.visibleHosts), ['linsrv-01', 'winsrv-01']);
      await b.close();
    });
  });

  group('Patch Health', () {
    PatchFailure failure(String id, String hostId) => patchFailureFromJson({
          'id': id,
          'hostId': hostId,
          'hostname': hostId,
          'applicationName': 'Firefox',
          'details': 'exit 1',
          'firstFailedUtc': '2026-12-01T02:00:00Z',
          'lastFailedUtc': '2026-12-09T02:00:00Z',
          'failureCount': 2,
          'resolution': 'Outstanding',
          'hasScript': false,
          'canFix': false,
        });

    test('leaves out the servers and their failures, and counts end-user devices as the fleet', () {
      final items = buildHealthItems(failures: [failure('f1', 'laptop'), failure('f2', 'winsrv')], hosts: _fleet);

      expect([for (final i in items) i.hostId], ['laptop']);
      expect(endUserDevices(_fleet).length, 2);
    });
  });
}
