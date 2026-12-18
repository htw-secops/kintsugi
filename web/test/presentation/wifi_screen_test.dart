import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/wifi_network.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/wifi_usecases.dart';
import 'package:kintsugi_web/presentation/wifi/host_wifi_panel.dart';
import 'package:kintsugi_web/presentation/wifi/wifi_bloc.dart';
import 'package:kintsugi_web/presentation/wifi/wifi_screen.dart';

/// A stand-in for `/api/admin/wifi-networks`. Every name is made up; the passwords are examples.
class _FakeWifi implements WifiRepository {
  _FakeWifi(this.networks);

  List<WifiNetwork> networks;
  final calls = <String>[];
  final drafts = <WifiNetworkDraft>[];
  ApiException? refuseNextSave;
  List<WifiNetworkHost> networkHosts = const [];

  @override
  Future<List<WifiNetwork>> read() async => networks;

  @override
  Future<void> save(String? id, WifiNetworkDraft draft) async {
    calls.add('save ${id ?? 'new'} ${draft.ssid}');
    drafts.add(draft);
    if (refuseNextSave case final error?) {
      refuseNextSave = null;
      throw error;
    }
    networks = [
      for (final n in networks) if (n.id != id) n,
      WifiNetwork(id: id ?? 'new', ssid: draft.ssid, security: draft.security, everyone: draft.everyone),
    ];
  }

  @override
  Future<void> delete(String id) async {
    calls.add('delete $id');
    networks = [for (final n in networks) if (n.id != id) n];
  }

  @override
  Future<List<WifiNetworkHost>> hosts(String networkId) async {
    calls.add('hosts $networkId');
    return networkHosts;
  }

  @override
  Future<List<HostWifi>> forHost(String hostId) async => const [
        HostWifi(networkId: 'n1', ssid: 'Example Corp Wi-Fi', networkRevision: 2, state: WifiHostState.installed, revision: 2),
      ];
}

const _network = WifiNetwork(
  id: 'n1',
  ssid: 'Example Corp Wi-Fi',
  security: WifiSecurity.wpa2Personal,
  hidden: true,
  pilotHosts: [WifiPilotHost(id: 'h1', name: 'TEST-PC-01')],
  revision: 2,
  served: 5,
  current: 3,
  older: 1,
  failed: 1,
  joinedCurrent: 2,
  installedAnyRevision: 4,
);

WifiBloc _bloc(WifiRepository repository) => WifiBloc(
      getNetworks: GetWifiNetworks(repository),
      saveNetwork: SaveWifiNetwork(repository),
      deleteNetwork: DeleteWifiNetwork(repository),
      getHosts: GetWifiNetworkHosts(repository),
    );

void main() {
  late _FakeWifi repository;

  setUp(() => repository = _FakeWifi(const [_network]));
  tearDown(() => locator.reset());

  group('the bloc', () {
    Future<WifiBloc> loaded() async {
      final bloc = _bloc(repository)..add(const WifiRequested());
      await bloc.stream.firstWhere((s) => !s.loading);
      return bloc;
    }

    test('starts loading, then holds the list', () async {
      final bloc = _bloc(repository);
      expect(bloc.state.loading, isTrue);
      bloc.add(const WifiRequested());
      final after = await bloc.stream.firstWhere((s) => !s.loading);
      expect(after.networks!.single.ssid, 'Example Corp Wi-Fi');
      await bloc.close();
    });

    test('a failed load says so and stops loading', () async {
      final bloc = _bloc(_Refusing());
      bloc.add(const WifiRequested());
      final after = await bloc.stream.firstWhere((s) => !s.loading);
      expect(after.networks, isNull);
      expect(after.error, 'down');
      await bloc.close();
    });

    test('an accepted save re-reads the list and counts the save', () async {
      final bloc = await loaded();
      bloc.add(const WifiSaved(null, WifiNetworkDraft(ssid: 'Example Guest', security: WifiSecurity.wpa2Personal, password: 'example pass 1')));
      final after = await bloc.stream.firstWhere((s) => !s.busy && s.savedCount == 1);

      expect(after.networks!.map((n) => n.ssid), contains('Example Guest'));
      expect(after.notice, contains('Added Example Guest'));
      await bloc.close();
    });

    test("a 400's field errors go to their fields, and the save is not counted", () async {
      final bloc = await loaded();
      repository.refuseNextSave = const ApiException('x', statusCode: 400, validationErrors: {
        'Passphrase': ['The password must be 8 to 63 characters.'],
        'request': ['Something else.'],
      });
      bloc.add(const WifiSaved('n1', WifiNetworkDraft(ssid: 'Example', security: WifiSecurity.wpa2Personal)));
      final after = await bloc.stream.firstWhere((s) => !s.busy);

      expect(after.savedCount, 0);
      expect(after.saveFieldErrors, {'passphrase': ['The password must be 8 to 63 characters.']});
      expect(after.saveError, 'Something else.');
      await bloc.close();
    });

    test('a 409 with no field becomes the dialog-level error', () async {
      final bloc = await loaded();
      repository.refuseNextSave = const ApiException('There is already a network called Example.', statusCode: 409);
      bloc.add(const WifiSaved(null, WifiNetworkDraft(ssid: 'Example', security: WifiSecurity.wpa2Personal, password: 'example pass 1')));
      final after = await bloc.stream.firstWhere((s) => !s.busy);
      expect(after.saveError, contains('already a network'));
      await bloc.close();
    });

    test('a delete re-reads the list and closes the open row', () async {
      final bloc = await loaded();
      bloc.add(const WifiRowToggled('n1'));
      await bloc.stream.firstWhere((s) => s.hosts != null);
      bloc.add(const WifiDeleted('n1'));
      final after = await bloc.stream.firstWhere((s) => !s.busy && s.notice != null);

      expect(after.networks, isEmpty);
      expect(after.expandedId, isNull);
      expect(after.notice, contains('Deleted Example Corp Wi-Fi'));
      expect(repository.calls, contains('delete n1'));
      await bloc.close();
    });
  });

  group('the screen', () {
    Future<void> pump(WidgetTester tester) async {
      locator
        ..registerSingleton(GetWifiNetworks(repository))
        ..registerSingleton(SaveWifiNetwork(repository))
        ..registerSingleton(DeleteWifiNetwork(repository))
        ..registerSingleton(GetWifiNetworkHosts(repository))
        ..registerSingleton(GetHostWifi(repository));

      tester.view.physicalSize = const Size(1600, 1400);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.reset);

      await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: WifiScreen())));
      await tester.pumpAndSettle();
    }

    testWidgets('lists a network with its tag, version and counts', (tester) async {
      await pump(tester);

      expect(find.text('Example Corp Wi-Fi'), findsOneWidget);
      expect(find.text('HIDDEN'), findsOneWidget);
      expect(find.text('WPA2-Personal'), findsOneWidget);
      expect(find.text('Pilot · 1 devices'), findsOneWidget);
      expect(find.text('3 / 5'), findsOneWidget);
      expect(find.descendant(of: find.byKey(const ValueKey('joined-n1')), matching: find.text('2')), findsOneWidget);
      expect(find.descendant(of: find.byKey(const ValueKey('failed-n1')), matching: find.text('1')), findsOneWidget);
    });

    testWidgets('clicking the SSID opens the device list', (tester) async {
      repository.networkHosts = [
        WifiNetworkHost(hostId: 'h1', hostname: 'TEST-PC-01', platform: 'Windows', state: WifiHostState.installed, revision: 2, lastJoinedUtc: DateTime.utc(2026, 12, 18, 1)),
      ];
      await pump(tester);

      await tester.tap(find.text('Example Corp Wi-Fi'));
      await tester.pumpAndSettle();

      expect(find.text('TEST-PC-01'), findsWidgets);
      expect(find.text('INSTALLED'), findsOneWidget);
    });

    testWidgets('delete asks with the installed count, then deletes', (tester) async {
      await pump(tester);

      await tester.tap(find.byKey(const ValueKey('delete-n1')));
      await tester.pumpAndSettle();
      expect(find.textContaining("Remove 'Example Corp Wi-Fi' from 4 devices?"), findsOneWidget);
      expect(find.textContaining('within an hour'), findsOneWidget);

      await tester.tap(find.text('Delete').last);
      await tester.pumpAndSettle();
      expect(repository.calls, contains('delete n1'));
    });

    testWidgets('the dialog: Save stays off until the passwords match and are valid; bytes are counted', (tester) async {
      await pump(tester);
      await tester.tap(find.byKey(const ValueKey('wifi-add')));
      await tester.pumpAndSettle();

      bool saveEnabled() => tester.widget<FilledButton>(find.descendant(of: find.byKey(const ValueKey('wifi-save')), matching: find.byType(FilledButton))).onPressed != null;

      await tester.enterText(find.byKey(const ValueKey('wifi-ssid')), 'Example Guest');
      await tester.enterText(find.byKey(const ValueKey('wifi-password')), 'example pass 1');
      expect(saveEnabled(), isFalse, reason: 'the confirmation is still blank');

      await tester.enterText(find.byKey(const ValueKey('wifi-confirm')), 'example pass 2');
      await tester.pump();
      expect(find.text('The two passwords do not match.'), findsOneWidget);
      expect(saveEnabled(), isFalse);

      await tester.enterText(find.byKey(const ValueKey('wifi-confirm')), 'example pass 1');
      await tester.pump();
      expect(saveEnabled(), isTrue);

      // 17 two-byte characters is 17 characters but 34 bytes.
      await tester.enterText(find.byKey(const ValueKey('wifi-ssid')), 'é' * 17);
      await tester.pump();
      expect(find.textContaining('longer than 32 bytes'), findsOneWidget);
      expect(saveEnabled(), isFalse);

      await tester.enterText(find.byKey(const ValueKey('wifi-ssid')), 'é' * 16);
      await tester.pump();
      expect(saveEnabled(), isTrue);

      await tester.enterText(find.byKey(const ValueKey('wifi-password')), 'short');
      await tester.enterText(find.byKey(const ValueKey('wifi-confirm')), 'short');
      await tester.pump();
      expect(saveEnabled(), isFalse);
    });

    testWidgets('the dialog: WPA3 shows the Mac warning, and a refused save keeps it open', (tester) async {
      await pump(tester);
      await tester.tap(find.byKey(const ValueKey('wifi-add')));
      await tester.pumpAndSettle();

      expect(find.byKey(const ValueKey('wifi-wpa3-note')), findsNothing);
      await tester.tap(find.byKey(const ValueKey('wifi-security')));
      await tester.pumpAndSettle();
      await tester.tap(find.text('WPA3-Personal').last);
      await tester.pumpAndSettle();
      expect(find.textContaining('Macs without MDM cannot join a WPA3-only network'), findsOneWidget);

      await tester.enterText(find.byKey(const ValueKey('wifi-ssid')), 'Example Guest');
      await tester.enterText(find.byKey(const ValueKey('wifi-password')), 'example pass 1');
      await tester.enterText(find.byKey(const ValueKey('wifi-confirm')), 'example pass 1');
      await tester.pump();
      repository.refuseNextSave = const ApiException('x', statusCode: 400, validationErrors: {'Ssid': ['Nope.']});
      await tester.tap(find.byKey(const ValueKey('wifi-save')));
      await tester.pumpAndSettle();

      expect(find.text('Nope.'), findsOneWidget);
      expect(find.byKey(const ValueKey('wifi-ssid')), findsOneWidget);

      await tester.tap(find.byKey(const ValueKey('wifi-save')));
      await tester.pumpAndSettle();
      expect(find.byKey(const ValueKey('wifi-ssid')), findsNothing, reason: 'accepted, so closed');
      expect(repository.drafts.last.security, WifiSecurity.wpa3Personal);
      expect(repository.drafts.last.everyone, isFalse, reason: 'a new network defaults to the pilot list');
    });

    testWidgets('editing: the password starts blank, saving a password change asks first, and blank keeps it', (tester) async {
      await pump(tester);
      await tester.tap(find.byKey(const ValueKey('edit-n1')));
      await tester.pumpAndSettle();

      expect(find.text('Leave blank to keep the current password'), findsWidgets);
      // Nothing changed: Save needs no confirmation and sends no password.
      await tester.tap(find.byKey(const ValueKey('wifi-save')));
      await tester.pumpAndSettle();
      expect(repository.drafts.single.password, isEmpty);
      expect(find.textContaining('changes'), findsNothing);

      await tester.tap(find.byKey(const ValueKey('edit-new')).evaluate().isEmpty ? find.byKey(const ValueKey('edit-n1')) : find.byKey(const ValueKey('edit-new')));
      await tester.pumpAndSettle();
    });

    testWidgets('editing a signed field on a network devices have asks first', (tester) async {
      await pump(tester);
      await tester.tap(find.byKey(const ValueKey('edit-n1')));
      await tester.pumpAndSettle();

      await tester.enterText(find.byKey(const ValueKey('wifi-password')), 'a new password 1');
      await tester.enterText(find.byKey(const ValueKey('wifi-confirm')), 'a new password 1');
      await tester.pump();
      await tester.tap(find.byKey(const ValueKey('wifi-save')));
      await tester.pumpAndSettle();

      expect(find.textContaining("This changes 'Example Corp Wi-Fi' on 4 devices within an hour."), findsOneWidget);
      expect(repository.drafts, isEmpty, reason: 'not sent until confirmed');
      await tester.tap(find.text('Save').last);
      await tester.pumpAndSettle();
      expect(repository.drafts.single.password, 'a new password 1');
    });

    testWidgets('switching to Every device asks with the platform list', (tester) async {
      await pump(tester);
      await tester.tap(find.byKey(const ValueKey('edit-n1')));
      await tester.pumpAndSettle();

      await tester.tap(find.byKey(const ValueKey('wifi-macos')));
      await tester.tap(find.byKey(const ValueKey('wifi-send-everyone')));
      await tester.pumpAndSettle();
      await tester.tap(find.byKey(const ValueKey('wifi-save')));
      await tester.pumpAndSettle();

      expect(find.text("Send 'Example Corp Wi-Fi' to every Windows and Linux device?"), findsOneWidget);
      await tester.tap(find.text('Send'));
      await tester.pumpAndSettle();
      expect(repository.drafts.single.everyone, isTrue);
    });

    testWidgets('replaces takes chips, and Save needs a platform', (tester) async {
      await pump(tester);
      await tester.tap(find.byKey(const ValueKey('wifi-add')));
      await tester.pumpAndSettle();

      await tester.enterText(find.byKey(const ValueKey('wifi-replace-input')), 'Example Old');
      await tester.testTextInput.receiveAction(TextInputAction.done);
      await tester.pumpAndSettle();
      expect(find.byKey(const ValueKey('wifi-replace-Example Old')), findsOneWidget);
      expect(find.text('Devices forget these once they have joined this network.'), findsOneWidget);

      for (final k in ['wifi-windows', 'wifi-macos', 'wifi-linux']) {
        await tester.tap(find.byKey(ValueKey(k)));
      }
      await tester.pump();
      expect(find.text('Pick at least one platform.'), findsOneWidget);
    });

    testWidgets('the host panel lists the device\'s networks', (tester) async {
      locator.registerSingleton(GetHostWifi(repository));
      await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: HostWifiPanel(hostId: 'h1'))));
      await tester.pumpAndSettle();

      expect(HostWifiPanel.available, isTrue);
      expect(find.text('WI-FI'), findsOneWidget);
      expect(find.text('Example Corp Wi-Fi'), findsOneWidget);
      expect(find.text('2 of 2'), findsOneWidget);
    });
  });
}

class _Refusing extends _FakeWifi {
  _Refusing() : super(const []);

  @override
  Future<List<WifiNetwork>> read() async => throw const ApiException('down', statusCode: 500);
}
