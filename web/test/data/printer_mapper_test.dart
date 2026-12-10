import 'dart:convert';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:kintsugi_web/core/network/api_client.dart';
import 'package:kintsugi_web/data/models/printer_mapper.dart';
import 'package:kintsugi_web/data/repositories/printer_repository_impl.dart';
import 'package:kintsugi_web/domain/entities/printer.dart';
import 'package:kintsugi_web/presentation/printers/printers_bloc.dart';

/// The Printers screen's DTOs, pinned as `AdminPrintersController` writes them
/// (`Kintsugi.Application/Printers/PrinterDtos.cs`): camelCase, the four enums as **names**. Nothing
/// else cross-checks the two sides, so a renamed C# property shows up here or nowhere. All names and
/// addresses are made up; 192.0.2.0/24 and 198.51.100.0/24 are documentation ranges.
void main() {
  const printerJson = {
    'id': '7a1c3f4e-0000-4000-8000-000000000001',
    'name': 'Example Level 2 Colour',
    'address': '192.0.2.10',
    'driverPackageId': '7a1c3f4e-0000-4000-8000-0000000000d1',
    'driverPackageFileName': 'example-universal.zip',
    'driverName': 'Example Universal PCL6',
    'color': true,
    'duplex': 'TwoSidedShortEdge',
    'paper': 'A3',
    'securePrint': 'Fujifilm',
    'replaces': ['Old Level 2'],
    'office': 'Example Office',
    'networks': ['192.0.2.0/24', '198.51.100.0/24'],
    'networksActive': true,
    'assignedHostNames': ['TEST-PC-01'],
    'appliesTo': 10,
    'installed': 6,
    'failed': 1,
    'createdAtUtc': '2026-12-08T01:02:03+00:00',
    'updatedAtUtc': '2026-12-08T02:03:04+00:00',
    'updatedBy': 'admin@example.com',
    'printDefaults': '<psf:PrintTicket/>',
  };

  final packageJson = {
    'id': '7a1c3f4e-0000-4000-8000-0000000000d1',
    'fileName': 'example-universal.zip',
    'sha256': 'ab' * 32,
    'sizeBytes': 12345678,
    'uploadedBy': 'admin@example.com',
    'uploadedUtc': '2026-12-08T00:00:00+00:00',
    'usedBy': 2,
  };

  group('PrintersScreenDto', () {
    test('reads a printer and a driver package, the enums as names', () {
      final overview = printersOverviewFromJson({
        'printers': [printerJson],
        'driverPackages': [packageJson],
        'officePublicAddresses': ['203.0.113.7/32'],
      });
      expect(overview.officePublicAddresses, ['203.0.113.7/32']);
      expect(printersOverviewFromJson({'printers': [], 'driverPackages': []}).officePublicAddresses, isEmpty);

      final printer = overview.printers.single;
      expect(printer.id, '7a1c3f4e-0000-4000-8000-000000000001');
      expect(printer.name, 'Example Level 2 Colour');
      expect(printer.address, '192.0.2.10');
      expect(printer.driverPackageId, '7a1c3f4e-0000-4000-8000-0000000000d1');
      expect(printer.driverPackageFileName, 'example-universal.zip');
      expect(printer.driverName, 'Example Universal PCL6');
      expect(printer.color, isTrue);
      expect(printer.duplex, PrinterDuplex.twoSidedShortEdge);
      expect(printer.paper, 'A3');
      expect(printer.securePrint, PrinterSecurePrint.fujifilm);
      expect(printer.replaces, ['Old Level 2']);
      expect(printer.office, 'Example Office');
      expect(printer.networks, ['192.0.2.0/24', '198.51.100.0/24']);
      expect(printer.networksActive, isTrue);
      expect(printer.assignedHostNames, ['TEST-PC-01']);
      expect([printer.appliesTo, printer.installed, printer.failed, printer.pending], [10, 6, 1, 3]);
      expect(printer.createdAtUtc, DateTime.utc(2026, 12, 8, 1, 2, 3).toLocal());
      expect(printer.updatedAtUtc, DateTime.utc(2026, 12, 8, 2, 3, 4).toLocal());
      expect(printer.updatedBy, 'admin@example.com');
      expect(printer.printDefaults, '<psf:PrintTicket/>');

      final package = overview.driverPackages.single;
      expect(package.fileName, 'example-universal.zip');
      expect(package.sha256, 'ab' * 32);
      expect(package.sizeBytes, 12345678);
      expect(package.uploadedBy, 'admin@example.com');
      expect(package.uploadedUtc, isNotNull);
      expect(package.usedBy, 2);
    });

    test('every enum name the server writes is read, and an unknown one is null rather than a guess', () {
      for (final duplex in PrinterDuplex.values) {
        expect(printerDuplexFromJson(duplex.wireName), duplex);
      }
      for (final secure in PrinterSecurePrint.values) {
        expect(printerSecurePrintFromJson(secure.wireName), secure);
      }
      expect([for (final s in PrinterInstallState.values) s.wireName], ['Installed', 'Failed']);
      expect([for (final m in PrinterMatch.values) m.wireName], ['Network', 'List', 'Kept']);
      expect([for (final d in PrinterDuplex.values) d.wireName], ['OneSided', 'TwoSidedLongEdge', 'TwoSidedShortEdge']);
      expect([for (final s in PrinterSecurePrint.values) s.wireName], ['None', 'Canon', 'Fujifilm']);

      final printer = printerFromJson({...printerJson, 'duplex': 'Booklet', 'securePrint': 1});
      expect(printer.duplex, isNull);
      expect(printer.securePrint, isNull);
    });

    test('pending never goes below zero, and a missing office is null', () {
      final printer = printerFromJson({...printerJson, 'appliesTo': 1, 'installed': 1, 'failed': 1, 'office': null});
      expect(printer.pending, 0);
      expect(printer.office, isNull);
    });

    test('only the {printers, driverPackages} shape counts as the screen', () {
      expect(isPrintersOverviewJson({'printers': [], 'driverPackages': []}), isTrue);
      expect(isPrintersOverviewJson(null), isFalse);
      expect(isPrintersOverviewJson({'rows': []}), isFalse);
    });
  });

  test('PrinterHostDto', () {
    final host = printerHostFromJson({
      'hostId': 'h1',
      'hostname': 'TEST-PC-01',
      'ipAddress': '192.0.2.55',
      'match': 'Kept',
      'state': 'Failed',
      'detail': 'The driver did not install.',
      'reportedUtc': '2026-12-08T03:00:00+00:00',
    });

    expect(host.hostId, 'h1');
    expect(host.hostname, 'TEST-PC-01');
    expect(host.ipAddress, '192.0.2.55');
    expect(host.match, PrinterMatch.kept);
    expect(host.state, PrinterInstallState.failed);
    expect(host.detail, 'The driver did not install.');
    expect(host.reportedUtc, isNotNull);

    final unreported = printerHostFromJson({'hostId': 'h2', 'hostname': 'TEST-PC-02', 'match': 'Network', 'state': null});
    expect(unreported.state, isNull);
    expect(unreported.reportedUtc, isNull);
  });

  test('HostPrinterDto', () {
    final printer = hostPrinterFromJson({
      'printerId': 'p1',
      'name': 'Example Level 2 Colour',
      'office': 'Example Office',
      'match': 'Network',
      'isDefault': true,
      'state': 'Installed',
      'detail': null,
      'reportedUtc': '2026-12-08T03:00:00+00:00',
    });

    expect(printer.printerId, 'p1');
    expect(printer.name, 'Example Level 2 Colour');
    expect(printer.office, 'Example Office');
    expect(printer.match, PrinterMatch.network);
    expect(printer.isDefault, isTrue);
    expect(printer.state, PrinterInstallState.installed);
    expect(printer.detail, isNull);
  });

  test('PrinterImportDto', () {
    final result = printerImportResultFromJson({
      'dryRun': true,
      'rows': [
        {
          'name': 'Example Level 2 Colour',
          'office': 'Example Office',
          'network': '192.0.2.0',
          'driverPackage': 'example-universal.zip',
          'skipped': null,
        },
        {
          'name': 'Example Basement',
          'office': null,
          'network': null,
          'driverPackage': 'missing.zip',
          'skipped': "The driver package 'missing.zip' is not in the library yet: upload it first.",
        },
      ],
    });

    expect(result.dryRun, isTrue);
    expect(result.rows, hasLength(2));
    expect(result.importable, 1);
    expect(result.rows.first.network, '192.0.2.0');
    expect(result.rows.first.driverPackage, 'example-universal.zip');
    expect(result.rows.first.skipped, isNull);
    expect(result.rows.last.office, isNull);
    expect(result.rows.last.skipped, contains('missing.zip'));
  });

  test('SavePrinterRequest: the draft sends every field the controller binds, the enums as names', () {
    const draft = PrinterDraft(
      name: 'Example Level 2 Colour',
      address: '192.0.2.10',
      driverPackageId: 'd1',
      driverName: 'Example Universal PCL6',
      color: false,
      duplex: PrinterDuplex.oneSided,
      paper: 'Letter',
      securePrint: PrinterSecurePrint.canon,
      replaces: ['Old Level 2'],
      office: null,
      networks: ['192.0.2.0/24'],
      networksActive: false,
      hostNames: ['TEST-PC-01'],
      printDefaults: '<psf:PrintTicket/>',
    );

    expect(draft.toJson(), {
      'name': 'Example Level 2 Colour',
      'address': '192.0.2.10',
      'driverPackageId': 'd1',
      'driverName': 'Example Universal PCL6',
      'color': false,
      'duplex': 'OneSided',
      'paper': 'Letter',
      'securePrint': 'Canon',
      'replaces': ['Old Level 2'],
      'office': null,
      'networks': ['192.0.2.0/24'],
      'networksActive': false,
      'hostNames': ['TEST-PC-01'],
      'printDefaults': '<psf:PrintTicket/>',
    });
  });

  test('a server error key finds its form field whatever its case or JSON path', () {
    expect(printerFieldOf('DriverName'), 'drivername');
    expect(printerFieldOf(r'$.duplex'), 'duplex');
    expect(printerFieldOf('HostNames[0]'), 'hostnames');
    expect(printerFieldOf('request'), isNull);
  });

  group('PrinterRepositoryImpl', () {
    const screen = '{"printers":[],"driverPackages":[]}';

    PrinterRepositoryImpl answering(String body, void Function(http.Request) onRequest) =>
        PrinterRepositoryImpl(ApiClient(
          httpClient: MockClient((request) async {
            onRequest(request);
            return http.Response(body, 200, headers: {'content-type': 'application/json'});
          }),
        ));

    test('uploads a driver package as the multipart field "file", under its own file name', () async {
      late http.Request seen;
      await answering(screen, (r) => seen = r)
          .uploadDriverPackage('example-universal.zip', Uint8List.fromList([0x50, 0x4B, 0x03, 0x04]));

      expect(seen.method, 'POST');
      expect(seen.url.path, '/api/admin/printer-drivers');
      expect(seen.headers['content-type'], startsWith('multipart/form-data; boundary='));
      final body = latin1.decode(seen.bodyBytes);
      expect(body, contains('name="file"; filename="example-universal.zip"'));
      expect(body, contains('PK\u0003\u0004'));
    });

    test('adds with POST and edits with PUT on the printer', () async {
      final seen = <http.Request>[];
      final repository = answering(screen, seen.add);
      const draft = PrinterDraft(
        name: 'P',
        address: '192.0.2.1',
        driverPackageId: 'd1',
        driverName: 'D',
        color: false,
        duplex: PrinterDuplex.oneSided,
        paper: 'A4',
        securePrint: PrinterSecurePrint.none,
      );

      await repository.save(null, draft);
      await repository.save('p1', draft);

      expect([for (final r in seen) '${r.method} ${r.url.path}'], ['POST /api/admin/printers', 'PUT /api/admin/printers/p1']);
      expect(jsonDecode(seen.last.body)['duplex'], 'OneSided');
    });

    test('the import sends {json, hostNames, dryRun} and reads its rows', () async {
      late http.Request seen;
      final result = await answering('{"dryRun":true,"rows":[{"name":"P","skipped":null}]}', (r) => seen = r)
          .import(json: '{"printers":[]}', hostNames: ['TEST-PC-01'], dryRun: true);

      expect(seen.url.path, '/api/admin/printers/import');
      expect(jsonDecode(seen.body), {'json': '{"printers":[]}', 'hostNames': ['TEST-PC-01'], 'dryRun': true});
      expect(result.importable, 1);
    });

    test("reads a printer's PCs and a PC's printers from their own routes", () async {
      final seen = <String>[];
      final repository = PrinterRepositoryImpl(ApiClient(
        httpClient: MockClient((request) async {
          seen.add(request.url.path);
          return http.Response('[]', 200, headers: {'content-type': 'application/json'});
        }),
      ));

      await repository.hosts('p1');
      await repository.forHost('h1');

      expect(seen, ['/api/admin/printers/p1/hosts', '/api/admin/printers/hosts/h1']);
    });
  });
}
