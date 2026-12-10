import 'dart:convert';
import 'dart:typed_data';

import 'package:pdf/pdf.dart';
import 'package:pdf/widgets.dart' as pw;

import '../../domain/entities/host.dart';
import '../autonomy/autonomy_pdf.dart' show pdfSafe;
import 'hosts_filters.dart';

/// The row counts the Export data dialog offers.
const hostExportRowChoices = [200, 500, 1000];

/// A PDF page holds this many columns; more are put on further pages, repeating the hostname.
const _pdfColumnsPerPage = 8;

/// Everything the Hosts page can export, one column of the file each. [key] is the JSON property and the
/// SQL column name; [label] is the CSV and PDF header and the tick box in the dialog.
///
/// **No full name and no email, on purpose.** The host list carries only `assignedShortName`; the full
/// name and email come from one recorded "Reveal" (see web/CLAUDE.md, "Names and emails are private"),
/// and a file that carried them would be a way round that record. [user] is the short name.
enum HostExportColumn {
  hostname('hostname', 'Hostname'),
  serial('serial_number', 'Serial number'),
  user('user', 'User (short name)'),
  model('model', 'Model'),
  operatingSystem('operating_system', 'Operating system'),
  department('department', 'Department'),
  location('location', 'Location'),
  health('health', 'Health'),
  status('status', 'Status'),
  updates('updates', 'Updates'),
  cves('cves', 'CVEs'),
  securityAgents('security_agents', 'Security agents'),
  ipAddress('ip_address', 'IP address'),
  lastUptime('last_uptime', 'Last uptime');

  const HostExportColumn(this.key, this.label);

  final String key;
  final String label;

  /// Whether the dialog starts with this one ticked.
  bool get onByDefault => index < 8;

  /// What [host] has for this column: a string, a count, or null when it has nothing. Counts stay numbers so
  /// JSON and SQL write them as numbers. The count columns are the same two the table shows: app updates
  /// waiting, and CVEs not confirmed fixed.
  Object? valueOf(HostSummary host) => switch (this) {
        HostExportColumn.hostname => host.hostname,
        HostExportColumn.serial => host.serialNumber,
        HostExportColumn.user => host.assignedShortName,
        HostExportColumn.model => host.model,
        HostExportColumn.operatingSystem => host.operatingSystem,
        HostExportColumn.department => host.department,
        HostExportColumn.location => host.location,
        HostExportColumn.health => host.health.label,
        HostExportColumn.status => host.status.label,
        HostExportColumn.updates => host.appUpdatesAvailableCount,
        HostExportColumn.cves => host.unpatchedCveCount,
        HostExportColumn.securityAgents => securityAgentsLabel(host),
        HostExportColumn.ipAddress => host.ipAddress,
        HostExportColumn.lastUptime => host.lastSeenUtc?.toUtc().toIso8601String(),
      };
}

/// The files the dialog can make.
enum HostExportFormat {
  csv('CSV', 'csv', 'text/csv', 'Opens in Excel or Google Sheets.'),
  json('JSON', 'json', 'application/json', 'One object per host, for scripts and other tools.'),
  sql('SQL', 'sql', 'text/plain', 'INSERT statements for a table called hosts. Standard SQL (PostgreSQL, SQLite, SQL Server). For MySQL or MariaDB, turn on NO_BACKSLASH_ESCAPES first.'),
  pdf('PDF', 'pdf', 'application/pdf', 'A printable table. More than $_pdfColumnsPerPage columns continue on further pages.');

  const HostExportFormat(this.label, this.extension, this.mimeType, this.hint);

  final String label;
  final String extension;
  final String mimeType;
  final String hint;
}

/// The first [rows] of [hosts] (already filtered and sorted the way the table shows them) as [format] bytes,
/// with only [columns], in the order the enum lists them.
Future<Uint8List> buildHostExport(
  HostExportFormat format,
  List<HostSummary> hosts,
  Set<HostExportColumn> columns,
  int rows, {
  DateTime? now,
}) async {
  final chosen = [for (final c in HostExportColumn.values) if (columns.contains(c)) c];
  final picked = hosts.take(rows).toList();
  return switch (format) {
    HostExportFormat.csv => _text(hostsToCsv(picked, chosen)),
    HostExportFormat.json => _text(hostsToJson(picked, chosen)),
    HostExportFormat.sql => _text(hostsToSql(picked, chosen)),
    HostExportFormat.pdf => await hostsToPdf(picked, chosen, now: now ?? DateTime.now()),
  };
}

Uint8List _text(String text) => Uint8List.fromList(utf8.encode(text));

/// The CSV: a header row, then one row per host. A cell that starts with `=`, `+`, `-` or `@` gets a
/// leading apostrophe, because a spreadsheet would run it as a formula (a hostname or a model is
/// whatever an agent or an import said it was). A count is written as a number, untouched.
String hostsToCsv(List<HostSummary> hosts, List<HostExportColumn> columns) {
  String cell(Object? value) {
    if (value == null) return '';
    var text = '$value';
    if (value is String && RegExp(r'^[=+\-@\t\r]').hasMatch(text)) text = "'$text";
    return RegExp(r'[",\r\n]').hasMatch(text) ? '"${text.replaceAll('"', '""')}"' : text;
  }

  final lines = [
    columns.map((c) => cell(c.label)).join(','),
    for (final host in hosts) columns.map((c) => cell(c.valueOf(host))).join(','),
  ];
  return '${lines.join('\r\n')}\r\n';
}

/// A JSON array with one object per host, the keys being [HostExportColumn.key].
String hostsToJson(List<HostSummary> hosts, List<HostExportColumn> columns) => const JsonEncoder.withIndent('  ').convert([
      for (final host in hosts) {for (final c in columns) c.key: c.valueOf(host)},
    ]);

/// One `INSERT INTO hosts (...) VALUES (...);` per host. Strings are single-quoted with a quote doubled, a
/// missing value is NULL and a count is bare. It writes the data and not a `CREATE TABLE`: the types are the
/// reader's to choose. Only the quote is escaped, which is right for standard SQL; MySQL and MariaDB also
/// read a backslash as an escape unless `NO_BACKSLASH_ESCAPES` is on, so the dialog's hint says so.
String hostsToSql(List<HostSummary> hosts, List<HostExportColumn> columns) {
  String literal(Object? value) => switch (value) {
        null => 'NULL',
        int() => '$value',
        _ => "'${'$value'.replaceAll("'", "''")}'",
      };

  final names = columns.map((c) => c.key).join(', ');
  return '${[
    for (final host in hosts) 'INSERT INTO hosts ($names) VALUES (${columns.map((c) => literal(c.valueOf(host))).join(', ')});',
  ].join('\n')}\n';
}

/// A landscape A4 table. Helvetica is Latin-1 only, so text goes through [pdfSafe] first, as in the
/// Autonomy report. Columns past [_pdfColumnsPerPage] go on a further page of the same rows, with the
/// hostname repeated at the front so a row can be followed across.
Future<Uint8List> hostsToPdf(List<HostSummary> hosts, List<HostExportColumn> columns, {required DateTime now}) async {
  final doc = pw.Document(title: 'Hosts');
  final groups = <List<HostExportColumn>>[
    for (var i = 0; i < columns.length; i += _pdfColumnsPerPage)
      columns.sublist(i, i + _pdfColumnsPerPage > columns.length ? columns.length : i + _pdfColumnsPerPage),
  ];
  final date = now.toIso8601String().substring(0, 10);

  for (var g = 0; g < groups.length; g++) {
    final group = [
      if (g > 0 && !groups[g].contains(HostExportColumn.hostname) && columns.contains(HostExportColumn.hostname))
        HostExportColumn.hostname,
      ...groups[g],
    ];
    doc.addPage(pw.MultiPage(
      pageFormat: PdfPageFormat.a4.landscape,
      margin: const pw.EdgeInsets.all(28),
      header: (_) => pw.Padding(
        padding: const pw.EdgeInsets.only(bottom: 8),
        child: pw.Text(
          'Hosts, $date: ${hosts.length} host${hosts.length == 1 ? '' : 's'}'
          '${groups.length > 1 ? ' (columns ${g + 1} of ${groups.length})' : ''}',
          style: const pw.TextStyle(fontSize: 11, fontWeight: pw.FontWeight.bold),
        ),
      ),
      build: (_) => [
        pw.TableHelper.fromTextArray(
          headers: [for (final c in group) pdfSafe(c.label)],
          data: [
            for (final host in hosts) [for (final c in group) pdfSafe('${c.valueOf(host) ?? ''}')],
          ],
          headerStyle: const pw.TextStyle(fontSize: 8, fontWeight: pw.FontWeight.bold),
          cellStyle: const pw.TextStyle(fontSize: 7.5),
          headerDecoration: const pw.BoxDecoration(color: PdfColors.grey200),
          cellPadding: const pw.EdgeInsets.symmetric(horizontal: 3, vertical: 2),
          border: const pw.TableBorder(horizontalInside: pw.BorderSide(color: PdfColors.grey400, width: 0.3)),
        ),
      ],
    ));
  }
  if (columns.isEmpty) doc.addPage(pw.Page(build: (_) => pw.Text('No columns were chosen.')));

  return doc.save();
}
