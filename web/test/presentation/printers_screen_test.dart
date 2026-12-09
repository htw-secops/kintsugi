import 'dart:typed_data';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/printer.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/printer_usecases.dart';
import 'package:kintsugi_web/presentation/printers/host_printers_panel.dart';
import 'package:kintsugi_web/presentation/printers/printer_import_cubit.dart';
import 'package:kintsugi_web/presentation/printers/printers_bloc.dart';
import 'package:kintsugi_web/presentation/printers/printers_screen.dart';

/// A stand-in for `/api/admin/printers`. Answers every write with the whole screen, as the server
/// does, and records each call. Every name and address is made up (192.0.2.0/24 is a documentation range).
class _FakePrinters implements PrinterRepository {
  _FakePrinters(this.state);

  PrintersOverview state;
  final calls = <String>[];
  final drafts = <PrinterDraft>[];

  /// Thrown by the next save, then cleared.
  ApiException? refuseNextSave;
  ApiException? refuseDriverDelete;
  ApiException? refuseImport;
  List<PrinterHost> printerHosts = const [];
  List<HostPrinter> hostPrinters = const [];

  @override
  Future<PrintersOverview> read() async => state;

  @override
  Future<PrintersOverview> save(String? id, PrinterDraft draft) async {
    calls.add('save ${id ?? 'new'} ${draft.name}');
    drafts.add(draft);
    if (refuseNextSave case final error?) {
      refuseNextSave = null;
      throw error;
    }
    state = PrintersOverview(
      printers: [
        for (final p in state.printers) if (p.id != id) p,
        Printer(
          id: id ?? 'new',
          name: draft.name,
          address: draft.address,
          driverPackageId: draft.driverPackageId,
          driverName: draft.driverName,
          duplex: draft.duplex,
          paper: draft.paper,
          securePrint: draft.securePrint,
        ),
      ],
      driverPackages: state.driverPackages,
    );
    return state;
  }

  @override
  Future<PrintersOverview> delete(String id) async {
    calls.add('delete $id');
    state = PrintersOverview(
      printers: [for (final p in state.printers) if (p.id != id) p],
      driverPackages: state.driverPackages,
    );
    return state;
  }

  @override
  Future<List<PrinterHost>> hosts(String printerId) async {
    calls.add('hosts $printerId');
    return printerHosts;
  }

  @override
  Future<List<HostPrinter>> forHost(String hostId) async => hostPrinters;

  @override
  Future<PrintersOverview> uploadDriverPackage(String fileName, Uint8List bytes) async {
    calls.add('upload $fileName ${bytes.length}');
    return state;
  }

  @override
  Future<PrintersOverview> deleteDriverPackage(String id) async {
    calls.add('deleteDriver $id');
    if (refuseDriverDelete case final error?) throw error;
    return state;
  }

  ApiException? refuseOfficeAddresses;

  @override
  Future<PrintersOverview> saveOfficeAddresses(List<String> addresses) async {
    calls.add('officeAddresses ${addresses.join(',')}');
    if (refuseOfficeAddresses case final error?) throw error;
    state = PrintersOverview(printers: state.printers, driverPackages: state.driverPackages, officePublicAddresses: addresses);
    return state;
  }

  @override
  Future<PrinterImportResult> import({required String json, required List<String> hostNames, required bool dryRun}) async {
    calls.add('import ${dryRun ? 'dry' : 'real'} ${hostNames.join(',')}');
    if (refuseImport case final error?) throw error;
    return PrinterImportResult(
      dryRun: dryRun,
      rows: const [
        PrinterImportRow(name: 'Example Level 1', office: 'Example Office', network: '192.0.2.0', driverPackage: 'example.zip'),
        PrinterImportRow(name: 'Example Level 2', driverPackage: 'missing.zip', skipped: 'The driver package is not in the library yet.'),
      ],
    );
  }
}

const _package = PrinterDriverPackage(id: 'd1', fileName: 'example.zip', sizeBytes: 2500000, usedBy: 1);

const _printer = Printer(
  id: 'p1',
  name: 'Example Level 1',
  address: '192.0.2.10',
  driverPackageId: 'd1',
  driverPackageFileName: 'example.zip',
  driverName: 'Example Universal PCL6',
  duplex: PrinterDuplex.twoSidedLongEdge,
  paper: 'A4',
  securePrint: PrinterSecurePrint.none,
  office: 'Example Office',
  networks: ['192.0.2.0/24'],
  appliesTo: 5,
  installed: 3,
  failed: 1,
);

const _draft = PrinterDraft(
  name: 'Example Level 3',
  address: '192.0.2.30',
  driverPackageId: 'd1',
  driverName: 'Example Universal PCL6',
  color: false,
  duplex: PrinterDuplex.oneSided,
  paper: 'A4',
  securePrint: PrinterSecurePrint.none,
);

PrintersBloc _bloc(PrinterRepository repository) => PrintersBloc(
      getPrinters: GetPrinters(repository),
      savePrinter: SavePrinter(repository),
      deletePrinter: DeletePrinter(repository),
      getPrinterHosts: GetPrinterHosts(repository),
      uploadDriverPackage: UploadPrinterDriverPackage(repository),
      deleteDriverPackage: DeletePrinterDriverPackage(repository),
      saveOfficeAddresses: SaveOfficeAddresses(repository),
    );

void main() {
  late _FakePrinters repository;

  setUp(() => repository = _FakePrinters(const PrintersOverview(printers: [_printer], driverPackages: [_package])));
  tearDown(() => locator.reset());

  group('the bloc', () {
    Future<PrintersBloc> loaded() async {
      final bloc = _bloc(repository)..add(const PrintersRequested());
      await bloc.stream.firstWhere((s) => !s.loading);
      return bloc;
    }

    test('an accepted save adopts the screen it answers with and counts the save', () async {
      final bloc = await loaded();
      bloc.add(const PrinterSaved(null, _draft));
      final after = await bloc.stream.firstWhere((s) => !s.busy);

      expect(after.savedCount, 1);
      expect(after.printers.map((p) => p.name), contains('Example Level 3'));
      expect(after.notice, contains('Added Example Level 3'));
      expect(after.saveFieldErrors, isEmpty);
      expect(after.saveError, isNull);
      await bloc.close();
    });

    test("a 400's field errors go to their fields, and the save is not counted", () async {
      final bloc = await loaded();
      repository.refuseNextSave = const ApiException(
        'x',
        statusCode: 400,
        validationErrors: {
          'Address': ['An address is required.'],
          r'$.duplex': ['The JSON value could not be converted.'],
          'request': ['The request field is required.'],
        },
      );
      bloc.add(const PrinterSaved('p1', _draft));
      final after = await bloc.stream.firstWhere((s) => !s.busy);

      expect(after.savedCount, 0);
      expect(after.saveFieldErrors, {
        'address': ['An address is required.'],
        'duplex': ['The JSON value could not be converted.'],
      });
      // What names no field is still said, above the fields.
      expect(after.saveError, 'The request field is required.');
      await bloc.close();
    });

    test("a 409's message is the dialog's error, and opening the dialog again clears it", () async {
      final bloc = await loaded();
      repository.refuseNextSave =
          const ApiException("There is already a printer called 'Example Level 1'.", statusCode: 409);
      bloc.add(const PrinterSaved(null, _draft));
      final refused = await bloc.stream.firstWhere((s) => !s.busy);
      expect(refused.saveError, "There is already a printer called 'Example Level 1'.");
      expect(refused.error, isNull, reason: 'the refusal belongs to the dialog, not the page behind it');

      bloc.add(const PrinterEditorOpened());
      final reopened = await bloc.stream.first;
      expect(reopened.saveError, isNull);
      await bloc.close();
    });

    test('office addresses are saved and adopted, and a refusal is the page\'s error', () async {
      final bloc = await loaded();

      bloc.add(const PrinterOfficeAddressesSaved(['203.0.113.7']));
      var after = await bloc.stream.firstWhere((s) => !s.busy);
      expect(after.officeAddresses, ['203.0.113.7']);
      expect(after.notice, contains('Saved the office addresses'));

      repository.refuseOfficeAddresses = const ApiException("'office' is not an IPv4 network.", statusCode: 400);
      bloc.add(const PrinterOfficeAddressesSaved(['office']));
      after = await bloc.stream.firstWhere((s) => !s.busy);
      expect(after.error, contains('is not an IPv4 network'));
      expect(after.officeAddresses, ['203.0.113.7']);
      await bloc.close();
    });

    test('a driver package still in use is refused with the server\'s message', () async {
      final bloc = await loaded();
      repository.refuseDriverDelete = const ApiException(
        "'example.zip' is used by Example Level 1. Point them at another package first.",
        statusCode: 409,
      );
      bloc.add(const PrinterDriverDeleted('d1'));
      final after = await bloc.stream.firstWhere((s) => !s.busy);

      expect(after.error, contains('is used by Example Level 1'));
      expect(after.driverPackages, hasLength(1));
      await bloc.close();
    });

    test('expanding a row loads its PCs; collapsing it drops them', () async {
      repository.printerHosts = const [
        PrinterHost(hostId: 'h1', hostname: 'TEST-PC-01', match: PrinterMatch.list, state: PrinterInstallState.installed),
      ];
      final bloc = await loaded();
      bloc.add(const PrinterRowToggled('p1'));
      final open = await bloc.stream.firstWhere((s) => s.hosts != null);
      expect(open.expandedId, 'p1');
      expect(open.hosts!.single.hostname, 'TEST-PC-01');

      bloc.add(const PrinterRowToggled('p1'));
      final closed = await bloc.stream.first;
      expect(closed.expandedId, isNull);
      expect(closed.hosts, isNull);
      await bloc.close();
    });
  });

  group('the import cubit', () {
    test('Import is allowed only for exactly what the dry run was for', () async {
      final cubit = PrinterImportCubit(ImportPrinters(repository));
      final input = PrinterImportInput(json: '{"printers":[]}', hostNames: 'TEST-PC-01\n');

      expect(cubit.state.canImport(input), isFalse, reason: 'no dry run yet');
      await cubit.dryRun(input);
      expect(cubit.state.result!.dryRun, isTrue);
      expect(cubit.state.canImport(input), isTrue);

      // Another test PC typed after the dry run: what it showed no longer stands.
      final edited = PrinterImportInput(json: '{"printers":[]}', hostNames: 'TEST-PC-01\nTEST-PC-02');
      expect(cubit.state.canImport(edited), isFalse);
      await cubit.import(edited);
      expect(repository.calls.where((c) => c.startsWith('import real')), isEmpty);

      await cubit.import(input);
      expect(repository.calls, contains('import real TEST-PC-01'));
      expect(cubit.state.imported, isTrue);
      await cubit.close();
    });

    test('a refusal clears the dry run, so Import waits for a new one', () async {
      final cubit = PrinterImportCubit(ImportPrinters(repository));
      final input = PrinterImportInput(json: '{"printers":[]}', hostNames: '');
      await cubit.dryRun(input);

      repository.refuseImport = const ApiException('No host is registered as: TEST-PC-09. Nothing was saved.', statusCode: 400);
      await cubit.dryRun(input);

      expect(cubit.state.error, contains('TEST-PC-09'));
      expect(cubit.state.canImport(input), isFalse);
      await cubit.close();
    });
  });

  group('the screen', () {
    Future<void> pump(WidgetTester tester) async {
      locator
        ..registerSingleton(GetPrinters(repository))
        ..registerSingleton(SavePrinter(repository))
        ..registerSingleton(DeletePrinter(repository))
        ..registerSingleton(GetPrinterHosts(repository))
        ..registerSingleton(UploadPrinterDriverPackage(repository))
        ..registerSingleton(DeletePrinterDriverPackage(repository))
        ..registerSingleton(SaveOfficeAddresses(repository))
        ..registerSingleton(ImportPrinters(repository));

      tester.view.physicalSize = const Size(1600, 1400);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.reset);

      await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: PrintersScreen())));
      await tester.pumpAndSettle();
    }

    testWidgets('lists each printer with its counts, pending worked out, and says networks start off', (tester) async {
      await pump(tester);

      expect(find.text('Example Level 1'), findsWidgets);
      expect(find.text('192.0.2.10'), findsOneWidget);
      expect(find.text('192.0.2.0/24'), findsOneWidget);
      expect(find.text('OFF'), findsOneWidget);
      // Applies to 5, installed 3, failed 1: one PC has not reported.
      expect(find.descendant(of: find.byKey(const ValueKey('pending-p1')), matching: find.text('1')), findsOneWidget);
      expect(find.textContaining('networks start switched off'), findsOneWidget);
      expect(find.text('example.zip'), findsWidgets);
    });

    testWidgets('a refused save keeps the dialog open with the error under its field; an accepted one closes it',
        (tester) async {
      await pump(tester);

      await tester.tap(find.text('Add Printer'));
      await tester.pumpAndSettle();
      expect(find.text('Add Printer'), findsNWidgets(2), reason: 'the button and the dialog title');

      await tester.enterText(find.byKey(const ValueKey('printer-name')), 'Example Level 3');
      await tester.enterText(find.byKey(const ValueKey('printer-address')), 'not an address!');
      await tester.enterText(find.byKey(const ValueKey('printer-driver-name')), 'Example Universal PCL6');
      await tester.tap(find.byKey(const ValueKey('printer-driver-package')));
      await tester.pumpAndSettle();
      await tester.tap(find.text('example.zip').last);
      await tester.pumpAndSettle();
      await tester.enterText(find.byKey(const ValueKey('printer-networks')), '192.0.2.0/24\n');
      await tester.enterText(find.byKey(const ValueKey('printer-hosts')), 'TEST-PC-01\nTEST-PC-02');

      repository.refuseNextSave = const ApiException(
        'x',
        statusCode: 400,
        validationErrors: {'Address': ['That is not a printer address.']},
      );
      await tester.tap(find.byKey(const ValueKey('printer-save')));
      await tester.pumpAndSettle();

      expect(find.text('That is not a printer address.'), findsOneWidget);
      expect(find.byKey(const ValueKey('printer-name')), findsOneWidget, reason: 'the dialog is still open');

      await tester.enterText(find.byKey(const ValueKey('printer-address')), '192.0.2.30');
      await tester.tap(find.byKey(const ValueKey('printer-save')));
      await tester.pumpAndSettle();

      expect(find.byKey(const ValueKey('printer-name')), findsNothing, reason: 'the dialog closed');
      expect(find.textContaining('Added Example Level 3'), findsOneWidget);
      final sent = repository.drafts.last;
      expect(sent.address, '192.0.2.30');
      expect(sent.driverPackageId, 'd1');
      expect(sent.duplex, PrinterDuplex.twoSidedLongEdge, reason: "a new printer starts as the import's default");
      expect(sent.networks, ['192.0.2.0/24']);
      expect(sent.networksActive, isFalse, reason: 'networks start switched off');
      expect(sent.hostNames, ['TEST-PC-01', 'TEST-PC-02']);
      expect(sent.printDefaults, isNull, reason: 'a blank box sends none');
    });

    testWidgets('the print defaults box names the queue in its capture command and sends what is pasted, trimmed',
        (tester) async {
      await pump(tester);

      await tester.tap(find.byKey(const ValueKey('edit-p1')));
      await tester.pumpAndSettle();
      expect(find.textContaining("(Get-PrintConfiguration -PrinterName 'Example Level 1')"), findsOneWidget);

      await tester.enterText(find.byKey(const ValueKey('printer-print-defaults')), '  <psf:PrintTicket/>\n');
      await tester.tap(find.byKey(const ValueKey('printer-save')));
      await tester.pumpAndSettle();

      expect(repository.drafts.last.printDefaults, '<psf:PrintTicket/>');
    });

    testWidgets('editing sends the printer\'s id, and a 409 shows above the fields', (tester) async {
      await pump(tester);

      await tester.tap(find.byKey(const ValueKey('edit-p1')));
      await tester.pumpAndSettle();
      expect(find.text('Edit Example Level 1'), findsOneWidget);

      repository.refuseNextSave = const ApiException("There is already a printer called 'Example Level 2'.", statusCode: 409);
      await tester.tap(find.byKey(const ValueKey('printer-save')));
      await tester.pumpAndSettle();

      expect(repository.calls, contains('save p1 Example Level 1'));
      expect(
        find.descendant(of: find.byKey(const ValueKey('printer-save-error')), matching: find.textContaining('already a printer')),
        findsOneWidget,
      );
    });

    testWidgets('the office addresses are edited one per line, and Cancel sends nothing', (tester) async {
      await pump(tester);
      expect(find.textContaining('None yet'), findsOneWidget);

      await tester.tap(find.byKey(const ValueKey('edit-office-addresses')));
      await tester.pumpAndSettle();
      await tester.tap(find.text('Cancel'));
      await tester.pumpAndSettle();
      expect(repository.calls.where((c) => c.startsWith('officeAddresses')), isEmpty);

      await tester.tap(find.byKey(const ValueKey('edit-office-addresses')));
      await tester.pumpAndSettle();
      await tester.enterText(find.byKey(const ValueKey('office-addresses')), '203.0.113.7\n\n 192.0.2.0/28 ');
      await tester.tap(find.byKey(const ValueKey('office-addresses-save')));
      await tester.pumpAndSettle();

      expect(repository.calls, contains('officeAddresses 203.0.113.7,192.0.2.0/28'));
      expect(find.text('192.0.2.0/28'), findsOneWidget);
    });

    testWidgets('delete asks first, and only Delete deletes', (tester) async {
      await pump(tester);

      await tester.tap(find.byKey(const ValueKey('delete-p1')));
      await tester.pumpAndSettle();
      expect(find.text('Delete Example Level 1?'), findsOneWidget);
      await tester.tap(find.text('Cancel'));
      await tester.pumpAndSettle();
      expect(repository.calls.where((c) => c.startsWith('delete ')), isEmpty);

      await tester.tap(find.byKey(const ValueKey('delete-p1')));
      await tester.pumpAndSettle();
      await tester.tap(find.text('Delete').last);
      await tester.pumpAndSettle();
      expect(repository.calls, contains('delete p1'));
    });

    testWidgets('the import dry-runs first, lists skips with their reason, then imports and reloads', (tester) async {
      await pump(tester);

      await tester.tap(find.text('Import from NinjaOne'));
      await tester.pumpAndSettle();

      final importButton = find.byKey(const ValueKey('import-run'));
      await tester.enterText(find.byKey(const ValueKey('import-json')), '{"printers":[]}');
      await tester.enterText(find.byKey(const ValueKey('import-hosts')), 'TEST-PC-01');
      await tester.pump();
      await tester.tap(importButton);
      await tester.pump();
      expect(repository.calls.where((c) => c.startsWith('import')), isEmpty, reason: 'Import waits for a dry run');

      await tester.tap(find.byKey(const ValueKey('import-dry-run')));
      await tester.pumpAndSettle();
      expect(repository.calls, ['import dry TEST-PC-01']);
      expect(find.textContaining('Import would add 1 printer'), findsOneWidget);
      expect(find.text('The driver package is not in the library yet.'), findsOneWidget);

      await tester.tap(importButton);
      await tester.pumpAndSettle();
      expect(repository.calls.last, 'import real TEST-PC-01');

      await tester.tap(find.text('Close'));
      await tester.pumpAndSettle();
      expect(find.textContaining('Imported 1 printer with their networks switched off'), findsOneWidget);
    });
  });

  testWidgets("the host page's panel lists the PC's printers and which is the default", (tester) async {
    repository.hostPrinters = const [
      HostPrinter(
        printerId: 'p1',
        name: 'Example Level 1',
        office: 'Example Office',
        match: PrinterMatch.network,
        isDefault: true,
        state: PrinterInstallState.failed,
        detail: 'The driver did not install.',
      ),
      HostPrinter(printerId: 'p2', name: 'Example Level 2', match: PrinterMatch.kept),
    ];
    expect(HostPrintersPanel.available, isFalse);
    locator.registerSingleton(GetHostPrinters(repository));
    expect(HostPrintersPanel.available, isTrue);

    tester.view.physicalSize = const Size(1400, 900);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(
      MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: SingleChildScrollView(child: HostPrintersPanel(hostId: 'h1')))),
    );
    await tester.pumpAndSettle();

    expect(find.text('Example Level 1'), findsOneWidget);
    expect(find.text('Default'), findsOneWidget);
    expect(find.text('FAILED'), findsOneWidget);
    expect(find.text('The driver did not install.'), findsOneWidget);
    expect(find.text('PENDING'), findsOneWidget, reason: 'a printer the PC has not reported yet');
    expect(find.text('Kept'), findsOneWidget);
  });

  test('pending is never negative', () {
    expect(const Printer(id: 'x', name: 'x', address: 'x', driverPackageId: 'd', driverName: 'd', appliesTo: 1, installed: 2).pending, 0);
  });
}
