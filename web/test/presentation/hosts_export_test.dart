import 'dart:convert';
import 'dart:typed_data';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/platform/file_saver.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/host.dart';
import 'package:kintsugi_web/presentation/hosts/hosts_export.dart';
import 'package:kintsugi_web/presentation/hosts/hosts_export_dialog.dart';

HostSummary _host(
  String name, {
  String? user,
  String? department,
  int updates = 0,
  int cves = 0,
  DateTime? seen,
}) =>
    HostSummary(
      id: 'id-$name',
      hostname: name,
      serialNumber: 'S-$name',
      operatingSystem: 'Windows 11',
      ipAddress: '10.0.0.1',
      status: HostStatus.online,
      lastSeenUtc: seen,
      agentVersion: null,
      operatingSystemUpdateAvailable: false,
      operatingSystemLatestVersion: null,
      appUpdatesAvailableCount: updates,
      unpatchedCveCount: cves,
      patchedCveCount: 0,
      removalRequested: false,
      department: department,
      assignedShortName: user,
      securityAgents: 'MISSING',
    );

class _Saver implements FileSaver {
  final saved = <(Uint8List, String, String?)>[];

  @override
  Future<void> save(Uint8List bytes, String fileName, {String mimeType = 'application/octet-stream'}) async =>
      saved.add((bytes, fileName, mimeType));
}

void main() {
  const cols = [HostExportColumn.hostname, HostExportColumn.department, HostExportColumn.updates];

  group('the files', () {
    final hosts = [_host('alpha', department: 'HR, "Sydney"', updates: 3), _host('=bad', updates: 0)];

    test('CSV has a header, quotes what needs it, and defuses a formula', () {
      final csv = hostsToCsv(hosts, cols);
      expect(csv.split('\r\n'), ['Hostname,Department,Updates', 'alpha,"HR, ""Sydney""",3', "'=bad,,0", '']);
    });

    test('JSON has one object per host, keyed by the column key, with counts as numbers and a gap as null', () {
      final json = jsonDecode(hostsToJson(hosts, cols)) as List<dynamic>;
      expect(json, [
        {'hostname': 'alpha', 'department': 'HR, "Sydney"', 'updates': 3},
        {'hostname': '=bad', 'department': null, 'updates': 0},
      ]);
    });

    test('SQL writes one INSERT per host, doubling a quote, with NULL for a gap and bare numbers', () {
      final sql = hostsToSql([_host("o'neil", updates: 2)], cols);
      expect(sql, "INSERT INTO hosts (hostname, department, updates) VALUES ('o''neil', NULL, 2);\n");
    });

    test('SQL leaves a backslash as it is: standard SQL, so MySQL needs NO_BACKSLASH_ESCAPES (the dialog says so)', () {
      final sql = hostsToSql([_host(r'a\')], cols);
      expect(sql, startsWith(r"INSERT INTO hosts (hostname, department, updates) VALUES ('a\', NULL"));
      expect(HostExportFormat.sql.hint, contains('NO_BACKSLASH_ESCAPES'));
    });

    test('the last uptime is an ISO time, and the user is the short name only', () {
      final host = _host('a', user: 'J. Smith', seen: DateTime.utc(2026, 12, 10, 8, 30));
      expect(HostExportColumn.lastUptime.valueOf(host), '2026-12-10T08:30:00.000Z');
      expect(HostExportColumn.user.valueOf(host), 'J. Smith');
      expect(HostExportColumn.values.map((c) => c.key), isNot(contains('email')));
    });

    test('rows are cut to the first N, and columns come out in the enum order whatever the set order', () async {
      final many = [for (var i = 0; i < 700; i++) _host('h$i')];
      final bytes = await buildHostExport(
        HostExportFormat.csv,
        many,
        {HostExportColumn.updates, HostExportColumn.hostname},
        200,
      );
      final lines = utf8.decode(bytes).trimRight().split('\r\n');
      expect(lines.length, 201);
      expect(lines.first, 'Hostname,Updates');
      expect(lines[1], 'h0,0');
    });

    test('a PDF is made, and more than eight columns spill onto a further page, so the file grows', () async {
      Future<Uint8List> pdf(Set<HostExportColumn> columns) => buildHostExport(
            HostExportFormat.pdf,
            hosts,
            columns,
            200,
            now: DateTime.utc(2026, 12, 10),
          );
      final eight = await pdf(HostExportColumn.values.take(8).toSet());
      final all = await pdf(HostExportColumn.values.toSet());
      expect(utf8.decode(eight.sublist(0, 5)), '%PDF-');
      expect(all.length, greaterThan(eight.length));
    });
  });

  group('the dialog', () {
    late _Saver saver;

    setUp(() {
      saver = _Saver();
      locator.registerSingleton<FileSaver>(saver);
    });
    tearDown(() => locator.reset());

    Future<void> open(WidgetTester tester, List<HostSummary> hosts) async {
      tester.view.physicalSize = const Size(1400, 1600);
      tester.view.devicePixelRatio = 1;
      addTearDown(tester.view.reset);
      await tester.pumpWidget(MaterialApp(
        home: Builder(
          builder: (context) => TextButton(onPressed: () => showHostsExportDialog(context, hosts: hosts), child: const Text('go')),
        ),
      ));
      await tester.tap(find.text('go'));
      await tester.pumpAndSettle();
    }

    testWidgets('says what it will export, and saves a CSV of the first 200 hosts when asked', (tester) async {
      await open(tester, [for (var i = 0; i < 300; i++) _host('h$i')]);

      expect(find.text('Exports the first 300 of the 300 hosts the table is showing, with 8 of 14 columns, as CSV.'), findsOneWidget);

      await tester.tap(find.byKey(const Key('export-rows-200 rows')));
      await tester.pump();
      expect(find.text('Exports the first 200 of the 300 hosts the table is showing, with 8 of 14 columns, as CSV.'), findsOneWidget);

      await tester.tap(find.byKey(const Key('export-go')));
      await tester.pumpAndSettle();

      expect(saver.saved, hasLength(1));
      expect(saver.saved.single.$2, matches(RegExp(r'^hosts-\d{4}-\d{2}-\d{2}\.csv$')));
      expect(saver.saved.single.$3, 'text/csv');
      expect(utf8.decode(saver.saved.single.$1).trimRight().split('\r\n').length, 201);
    });

    testWidgets('a format and a column can be chosen, and the file follows', (tester) async {
      await open(tester, [_host('alpha', department: 'HR')]);

      await tester.tap(find.byKey(const Key('export-format-JSON')));
      await tester.tap(find.byKey(const Key('export-none')));
      await tester.pump();
      await tester.tap(find.byKey(const Key('export-column-hostname')));
      await tester.tap(find.byKey(const Key('export-column-department')));
      await tester.pump();
      await tester.tap(find.byKey(const Key('export-go')));
      await tester.pumpAndSettle();

      expect(saver.saved.single.$2, endsWith('.json'));
      expect(jsonDecode(utf8.decode(saver.saved.single.$1)), [
        {'hostname': 'alpha', 'department': 'HR'},
      ]);
    });

    testWidgets('with no column chosen it says so and saves nothing', (tester) async {
      await open(tester, [_host('alpha')]);

      await tester.tap(find.byKey(const Key('export-none')));
      await tester.pump();
      await tester.tap(find.byKey(const Key('export-go')));
      await tester.pumpAndSettle();

      expect(find.text('Choose at least one column.'), findsOneWidget);
      expect(saver.saved, isEmpty);
    });
  });
}
