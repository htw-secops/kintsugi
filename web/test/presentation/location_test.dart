import 'package:bloc_test/bloc_test.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/data/models/location_mapper.dart';
import 'package:kintsugi_web/domain/entities/location.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/location_usecases.dart';
import 'package:kintsugi_web/presentation/locations/locations_bloc.dart';
import 'package:kintsugi_web/presentation/settings/location_settings_bloc.dart';
import 'package:kintsugi_web/presentation/settings/settings_state.dart';

// Coordinates are public landmarks (a capital city's GPO), never a real device's reading: the repo is public.
const _sydney = (-33.8678, 151.2073);
const _melbourne = (-37.8136, 144.9631);

LocationReading _reading(DateTime at, (double, double) where, {double accuracy = 35}) => LocationReading(
      capturedUtc: at,
      latitude: where.$1,
      longitude: where.$2,
      accuracyMetres: accuracy,
      source: 'wifi',
      trigger: 'timer',
    );

LatestHostLocation _pin(String id, String name, String? person, LocationReading reading) => LatestHostLocation(
      hostId: id,
      hostName: name,
      person: person,
      reading: reading,
      status: LocationStatus.ok,
      statusDetail: null,
      statusUtc: reading.capturedUtc,
    );

class _FakeRepository implements LocationRepository {
  List<LatestHostLocation> pins = [];
  List<LocationReading> readings = [];
  LocationSettings settings = const LocationSettings(retentionDays: 14);
  Object? latestError;
  final historyCalls = <(String, DateTime, DateTime)>[];

  @override
  Future<List<LatestHostLocation>> latest() async {
    if (latestError case final Object error) throw error;
    return pins;
  }

  @override
  Future<List<LocationReading>> history(String hostId, DateTime fromUtc, DateTime toUtc) async {
    historyCalls.add((hostId, fromUtc, toUtc));
    return readings;
  }

  @override
  Future<LocationSettings> readSettings() async => settings;

  @override
  Future<LocationSettings> updateSettings(LocationSettings value) async => settings = value;

  @override
  Future<HostLocationSummary> summary(String hostId) => throw UnimplementedError();

  @override
  Future<HostLocationSummary> setOverride(String hostId, {bool? enabled, int? intervalMinutes}) =>
      throw UnimplementedError();
}

LocationsBloc _locations(_FakeRepository repository, {String? initialHostId}) => LocationsBloc(
      getLatest: GetLatestLocations(repository),
      getHistory: GetHostLocationHistory(repository),
      getSettings: GetLocationSettings(repository),
      initialHostId: initialHostId,
      // Long enough that the poll never fires inside a test.
      pollInterval: const Duration(hours: 1),
      clock: () => DateTime(2026, 12, 16, 15, 30),
    );

Future<void> _settle() => Future<void>.delayed(const Duration(milliseconds: 10));

void main() {
  final now = DateTime.utc(2026, 12, 16, 3, 0);

  group('mapper', () {
    test('reads a pin, with the reading fields beside the host fields and the status as a camelCase word', () {
      final pin = latestHostLocationFromJson({
        'hostId': 'h1',
        'hostName': 'pc-1',
        'person': 'Alex M.',
        'capturedUtc': '2026-12-16T03:04:05Z',
        'receivedUtc': '2026-12-16T03:04:09Z',
        'latitude': -33.8678,
        'longitude': 151.2073,
        'accuracyMetres': 35,
        'source': 'ipAddress',
        'trigger': 'networkChange',
        'status': 'deviceLocationOff',
        'statusDetail': 'Location is off',
        'statusUtc': '2026-12-16T03:04:09Z',
      });

      expect(pin.label, 'Alex M.');
      expect(pin.reading.source, 'ipAddress');
      expect(pin.reading.trigger, 'networkChange');
      expect(pin.reading.accuracyMetres, 35);
      expect(pin.status, LocationStatus.deviceLocationOff);
      expect(locationWordLabel(pin.reading.source), 'IP address');
    });

    test('a pin with no person is labelled with the host name, and a status word it does not know reads as an error', () {
      final pin = latestHostLocationFromJson({'hostId': 'h1', 'hostName': 'pc-1', 'status': 'somethingNew'});
      expect(pin.label, 'pc-1');
      expect(pin.status, LocationStatus.error);
      expect(latestHostLocationFromJson({'hostId': 'h1', 'hostName': 'pc-1'}).status, isNull);
    });

    test('a pin is grey after 24 hours', () {
      final pin = _pin('h1', 'pc-1', null, _reading(now, _sydney));
      expect(pin.isStale(now.add(const Duration(hours: 23))), isFalse);
      expect(pin.isStale(now.add(const Duration(hours: 25))), isTrue);
    });

    test('reads the host panel summary, with and without a last reading', () {
      final summary = hostLocationSummaryFromJson({
        'enabledOverride': true,
        'intervalMinutesOverride': 15,
        'effective': {'enabled': true, 'intervalMinutes': 15},
        'status': 'noFix',
        'lastReading': {'capturedUtc': '2026-12-16T03:04:05Z', 'latitude': -37.8136, 'longitude': 144.9631, 'accuracyMetres': 12, 'source': 'wifi', 'trigger': 'timer'},
      });
      expect(summary.enabledOverride, isTrue);
      expect(summary.effective, const HostLocationPolicy(enabled: true, intervalMinutes: 15));
      expect(summary.status, LocationStatus.noFix);
      expect(summary.lastReading?.latitude, -37.8136);

      final bare = hostLocationSummaryFromJson({'effective': {'enabled': false, 'intervalMinutes': 60}});
      expect(bare.enabledOverride, isNull);
      expect(bare.lastReading, isNull);
    });

    test('an override is sent with its nulls, so clearing one clears it', () {
      expect(locationOverrideToJson(), {'enabled': null, 'intervalMinutes': null});
      expect(locationOverrideToJson(enabled: false, intervalMinutes: 30), {'enabled': false, 'intervalMinutes': 30});
    });

    test('the settings round-trip', () {
      const settings = LocationSettings(enabled: true, intervalMinutes: 10, retentionDays: 7);
      expect(locationSettingsFromJson(locationSettingsToJson(settings)), settings);
      expect(locationSettingsFromJson(const {}), const LocationSettings());
    });
  });

  group('LocationsBloc', () {
    blocTest<LocationsBloc, LocationsState>(
      'starts loading, then holds the pins and the retention window',
      build: () => _locations(_FakeRepository()
        ..pins = [_pin('h1', 'pc-1', 'Alex M.', _reading(now, _sydney)), _pin('h2', 'pc-2', null, _reading(now, _melbourne))]),
      wait: const Duration(milliseconds: 50),
      verify: (bloc) {
        expect(bloc.state.loading, isFalse);
        expect(bloc.state.pins.map((p) => p.label), ['Alex M.', 'pc-2']);
        expect(bloc.state.retentionDays, 14);
        expect(bloc.state.inHistory, isFalse);
      },
    );

    blocTest<LocationsBloc, LocationsState>(
      'with no readings it is loaded and empty',
      build: () => _locations(_FakeRepository()),
      wait: const Duration(milliseconds: 50),
      verify: (bloc) {
        expect(bloc.state.loading, isFalse);
        expect(bloc.state.pins, isEmpty);
        expect(bloc.state.error, isNull);
      },
    );

    blocTest<LocationsBloc, LocationsState>(
      'a failed read is shown, and the next read clears it',
      build: () => _locations(_FakeRepository()..latestError = const ApiException('boom')),
      act: (bloc) async {
        await _settle();
        expect(bloc.state.error, 'boom');
        expect(bloc.state.loading, isFalse);
      },
    );

    blocTest<LocationsBloc, LocationsState>(
      'tapping a marker opens its panel and tapping away closes it',
      build: () => _locations(_FakeRepository()..pins = [_pin('h1', 'pc-1', null, _reading(now, _sydney))]),
      act: (bloc) async {
        await _settle();
        bloc.add(const LocationsHostSelected('h1'));
        await _settle();
        expect(bloc.state.selectedHostId, 'h1');
        bloc.add(const LocationsHostSelected(null));
      },
      verify: (bloc) => expect(bloc.state.selectedHostId, isNull),
    );

    blocTest<LocationsBloc, LocationsState>(
      'history asks for the local day as a UTC span, holds the readings, and the way back clears it',
      build: () {
        final repository = _FakeRepository()
          ..readings = [_reading(now, _sydney), _reading(now.add(const Duration(minutes: 30)), _melbourne)];
        return _locations(repository);
      },
      act: (bloc) async {
        bloc.add(LocationsHistoryOpened('h1', day: DateTime(2026, 12, 10, 18)));
        await _settle();
        expect(bloc.state.inHistory, isTrue);
        expect(bloc.state.historyDay, DateTime(2026, 12, 10));
        expect(bloc.state.history, hasLength(2));
        expect(bloc.state.historyLoading, isFalse);
        bloc.add(const LocationsHistoryClosed());
      },
      verify: (bloc) {
        expect(bloc.state.inHistory, isFalse);
        expect(bloc.state.history, isEmpty);
      },
    );

    test('a day is a local midnight-to-midnight span, in UTC', () {
      final (from, to) = LocationsBloc.dayRange(DateTime(2026, 12, 10, 18, 45));
      expect(from, DateTime(2026, 12, 10).toUtc());
      expect(to, DateTime(2026, 12, 11).toUtc());
    });

    test('the deep link opens straight into that host\'s history for today', () async {
      final repository = _FakeRepository()..readings = [_reading(now, _sydney)];
      final bloc = _locations(repository, initialHostId: 'h9');
      await _settle();

      expect(bloc.state.historyHostId, 'h9');
      expect(bloc.state.historyDay, DateTime(2026, 12, 16)); // the pinned clock's day
      expect(repository.historyCalls.single.$1, 'h9');
      expect(bloc.state.history, hasLength(1));
      await bloc.close();
    });

    test('a history that fails says so and keeps the screen', () async {
      final repository = _FakeRepository();
      final bloc = LocationsBloc(
        getLatest: GetLatestLocations(repository),
        getHistory: GetHostLocationHistory(_ThrowingHistory()),
        getSettings: GetLocationSettings(repository),
        pollInterval: const Duration(hours: 1),
      );
      bloc.add(const LocationsHistoryOpened('h1'));
      await _settle();

      expect(bloc.state.historyError, 'span too long');
      expect(bloc.state.historyLoading, isFalse);
      await bloc.close();
    });
  });

  group('LocationSettingsBloc', () {
    LocationSettingsBloc build(_FakeRepository repository) => LocationSettingsBloc(
          getSettings: GetLocationSettings(repository),
          updateSettings: UpdateLocationSettings(repository),
        );

    blocTest<LocationSettingsBloc, SettingsState<LocationSettings>>(
      'loads the settings',
      build: () => build(_FakeRepository()),
      act: (bloc) => bloc.add(const LocationSettingsRequested()),
      verify: (bloc) {
        expect(bloc.state.loading, isFalse);
        expect(bloc.state.value, const LocationSettings(retentionDays: 14));
      },
    );

    blocTest<LocationSettingsBloc, SettingsState<LocationSettings>>(
      'saves, shows the confirmation, and clears it when the form is edited again',
      build: () => build(_FakeRepository()),
      act: (bloc) async {
        bloc.add(const LocationSettingsSaveRequested(LocationSettings(enabled: true, intervalMinutes: 15, retentionDays: 7)));
        await _settle();
        expect(bloc.state.saved, isTrue);
        bloc.add(const LocationSettingsEdited());
      },
      verify: (bloc) {
        expect(bloc.state.saved, isFalse);
        expect(bloc.state.value, const LocationSettings(enabled: true, intervalMinutes: 15, retentionDays: 7));
      },
    );

    blocTest<LocationSettingsBloc, SettingsState<LocationSettings>>(
      'a refused value comes back against its field',
      build: () => build(_RefusingRepository()),
      act: (bloc) => bloc.add(const LocationSettingsSaveRequested(LocationSettings(intervalMinutes: 1))),
      verify: (bloc) {
        expect(bloc.state.saving, isFalse);
        expect(bloc.state.saved, isFalse);
        expect(bloc.state.errorFor('intervalminutes'), 'between 5 and 1440');
      },
    );
  });
}

class _ThrowingHistory extends _FakeRepository {
  @override
  Future<List<LocationReading>> history(String hostId, DateTime fromUtc, DateTime toUtc) async =>
      throw const ApiException('span too long');
}

class _RefusingRepository extends _FakeRepository {
  @override
  Future<LocationSettings> updateSettings(LocationSettings value) async => throw const ApiException(
        'Validation failed',
        statusCode: 400,
        validationErrors: {
          'IntervalMinutes': ['between 5 and 1440'],
        },
      );
}
