import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/data/models/kev_findings_mapper.dart';
import 'package:kintsugi_web/domain/entities/kev_findings.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/host_usecases.dart';
import 'package:kintsugi_web/presentation/vulnerabilities/falcon_summary_screen.dart';

class _Repo implements KevFindingRepository {
  _Repo(this.result);
  final FalconSummary result;

  @override
  Future<HostKevFindings> forHost(String hostId) => throw UnimplementedError();

  @override
  Future<FalconSummary> summary() async => result;
}

Future<void> _open(WidgetTester tester, FalconSummary summary) async {
  tester.view.physicalSize = const Size(1200, 2400);
  tester.view.devicePixelRatio = 1;
  addTearDown(tester.view.reset);
  await locator.reset();
  locator.registerSingleton(GetFalconSummary(_Repo(summary)));
  await tester.pumpWidget(const MaterialApp(home: Scaffold(body: FalconSummaryScreen())));
  await tester.pumpAndSettle();
}

void main() {
  test('the mapper reads the summary and tolerates missing fields', () {
    final summary = falconSummaryFromJson({
      'connected': true,
      'openFindings': 12,
      'hostsOpen': 5,
      'overdueFindings': 3,
      'topCves': [
        {'cve': 'CVE-2024-1', 'hosts': 4, 'oldestFoundUtc': '2026-11-01T00:00:00+00:00'},
      ],
    });

    expect(summary.connected, isTrue);
    expect(summary.openFindings, 12);
    expect(summary.mismatches, 0);
    expect(summary.topCves.single.cve, 'CVE-2024-1');
    expect(summary.topCves.single.oldestFoundUtc, isNotNull);
    expect(falconSummaryFromJson({}).connected, isFalse);
  });

  testWidgets('shows the counts and the top CVEs', (tester) async {
    await _open(
      tester,
      const FalconSummary(
        connected: true,
        openFindings: 41,
        hostsOpen: 7,
        overdueFindings: 9,
        topCves: [FalconCveCount(cve: 'CVE-2024-1234', hosts: 6)],
      ),
    );

    expect(find.text('CONNECTED'), findsOneWidget);
    expect(find.text('41'), findsOneWidget);
    expect(find.text('Open findings'), findsOneWidget);
    expect(find.text('CVE-2024-1234'), findsOneWidget);
    expect(find.text('6 device(s)'), findsOneWidget);
  });

  testWidgets('says the numbers are not known when Falcon has never synced', (tester) async {
    await _open(tester, const FalconSummary());

    expect(find.text('NOT CONNECTED'), findsOneWidget);
    expect(find.textContaining('has not synced yet'), findsOneWidget);
    expect(find.text('No open finding is held.'), findsOneWidget);
  });

  testWidgets('says the numbers are not known when Falcon was switched off after a good sync', (tester) async {
    // The server deletes a switched-off source's rows and records nothing, so the status stays "ok" with no findings.
    await _open(tester, FalconSummary(lastSyncStatus: 'ok', lastSyncUtc: DateTime.utc(2026, 12, 8)));

    expect(find.text('NOT CONNECTED'), findsOneWidget);
    expect(find.textContaining('Falcon is not connected, so the numbers below are not known'), findsOneWidget);
  });

  testWidgets('a failed sync shows its error and warns the counts may be old', (tester) async {
    await _open(
      tester,
      const FalconSummary(lastSyncStatus: 'error', lastError: 'Falcon did not answer', openFindings: 2),
    );

    expect(find.text('LAST SYNC FAILED'), findsOneWidget);
    expect(find.textContaining('may be out of date'), findsOneWidget);
  });
}
