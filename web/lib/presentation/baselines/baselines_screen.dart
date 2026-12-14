import 'dart:math' as math;

import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:go_router/go_router.dart';

import '../../core/di/locator.dart';
import '../../core/router/app_router.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/baseline.dart';
import '../../domain/entities/enums.dart';
import '../../domain/usecases/baseline_usecases.dart';
import '../hosts/host_role_switch.dart';
import 'baselines_bloc.dart';

/// Every device baseline, with how many hosts comply. The Windows agent reads and reports each item,
/// and sets back only an `enforce` item on the server's write allowlist.
///
/// One side of the "End-user devices | Servers" switch at a time (IP-1141): a baseline acts only on hosts of its own
/// role, so the list, its counts and Import Baseline all follow the switch. The side is [role] from the address
/// (`?role=servers`, as on the Hosts page); the route reuses this screen when only that changes, so the loaded list
/// stays and [_BaselinesViewState.didUpdateWidget] follows the new side.
class BaselinesScreen extends StatelessWidget {
  const BaselinesScreen({super.key, this.role = HostRole.endUserDevice});

  final HostRole role;

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => BaselinesBloc(
          getBaselines: locator<GetBaselines>(),
          importBaseline: locator<ImportBaseline>(),
        )..add(const BaselinesLoadRequested()),
        child: _BaselinesView(routeRole: role),
      );
}

class _BaselinesView extends StatefulWidget {
  const _BaselinesView({required this.routeRole});

  final HostRole routeRole;

  @override
  State<_BaselinesView> createState() => _BaselinesViewState();
}

class _BaselinesViewState extends State<_BaselinesView> {
  late HostRole _role = widget.routeRole;

  @override
  void didUpdateWidget(_BaselinesView oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (widget.routeRole != oldWidget.routeRole) _role = widget.routeRole;
  }

  /// Flips the side here at once, and writes it into the address when there is a router (a test may pump the screen
  /// without one), so Back and a copied link land on this side.
  void _onRole(HostRole role) {
    setState(() => _role = role);
    GoRouter.maybeOf(context)?.go(Routes.baselinesFor(role));
  }

  @override
  Widget build(BuildContext context) => BlocBuilder<BaselinesBloc, BaselinesState<List<BaselineSummary>>>(
        builder: (context, state) {
          final all = state.data ?? const <BaselineSummary>[];
          final baselines = [for (final b in all) if (b.role == _role) b];
          final servers = _role == HostRole.server;
          return PageScaffold(
            title: 'Baselines',
            subtitle: 'What should be true on a device, read by its agent every hour. Items are audited; '
                'only an item marked enforce, on the write allowlist, is set back when it drifts.',
            children: [
              if (state.error != null) AlertBox.error(state.error!),
              if (state.notice != null) AlertBox.success(state.notice!),
              HostRoleSwitch(
                role: _role,
                endUserDeviceCount: all.where((b) => b.role == HostRole.endUserDevice).length,
                serverCount: all.where((b) => b.role == HostRole.server).length,
                onChanged: _onRole,
              ),
              const SizedBox(height: 20),
              SectionHeader(
                title: servers ? 'Server baselines' : 'Baselines',
                hints: [
                  const HintText(
                    'A baseline reaches a device only once a version is signed and the baseline is '
                    'assigned. Paste a baseline as JSON (the shape of baselines/master-daily.json) to '
                    'create one.',
                  ),
                  HintText(
                    servers
                        ? 'These act on servers only. One imported here is a server baseline, and no end-user '
                            'device is ever given it or counted in it.'
                        : 'These act on end-user devices only. No server is given them or counted in them; '
                            'servers have their own baselines, on the Servers side.',
                  ),
                ],
                actions: [
                  SecondaryButton(
                    label: 'Import Baseline',
                    busy: state.busy,
                    onPressed: () {
                      final bloc = context.read<BaselinesBloc>();
                      showImportDialog(
                        context,
                        title: servers ? 'Import a server baseline' : 'Import a baseline',
                        onImport: (json) => bloc.add(BaselineImportRequested(json, role: _role)),
                      );
                    },
                  ),
                ],
              ),
              if (state.loading && state.data == null)
                const Center(child: CircularProgressIndicator())
              else if (baselines.isEmpty)
                EmptyPanel(
                  servers
                      ? 'No server baselines yet. Baselines here act on servers only, and none of the end-user '
                          'baselines reach a server, so no server setting is checked or changed until one is added.'
                      : 'No baselines yet.',
                  key: const Key('baselines-empty'),
                )
              else
                KintsugiTable(
                  minWidth: 1100,
                  columns: complianceColumns([
                    const TableColumnSpec(label: 'Baseline', width: FlexColumnWidth(2)),
                    // At least as wide as the "Unsigned" chip, which a Text cannot narrow.
                    TableColumnSpec(
                      label: 'Signed Version',
                      width: TableColumnSpec.forContent(math.max(130.0, StatusChip.widthFor(context, 'Unsigned'))),
                    ),
                    const TableColumnSpec(label: 'Applies To', width: FlexColumnWidth(1.2)),
                    const TableColumnSpec(label: 'Settings', width: FixedColumnWidth(100), alignRight: true),
                  ]),
                  rows: [
                    for (final baseline in baselines)
                      KintsugiTableRow(
                        cells: [
                          LinkText(label: baseline.name, onTap: () => context.go(Routes.baseline(baseline.id))),
                          baseline.signedVersion == null
                              ? const StatusChip('Unsigned', statusKey: 'review-sign')
                              : Text('v${baseline.signedVersion}'
                                  '${baseline.latestVersion > baseline.signedVersion! ? ' (v${baseline.latestVersion} unsigned)' : ''}'),
                          Text(
                            '${baseline.assignedToAllWindowsHosts ? (servers ? 'Every Windows server · ' : 'Every Windows host · ') : ''}'
                            '${baseline.assignedApplicationName == null ? '' : 'With ${baseline.assignedApplicationName} · '}'
                            '${baseline.applicableHostCount} host(s)',
                          ),
                          Text('${baseline.settingCount}'),
                          ...complianceCells(baseline.totals),
                        ],
                      ),
                  ],
                ),
            ],
          );
        },
      );
}

/// [leading] followed by one column per compliance state — shared by every Baselines table.
List<TableColumnSpec> complianceColumns(List<TableColumnSpec> leading) => [
      ...leading,
      const TableColumnSpec(label: 'Compliant', width: FixedColumnWidth(110), alignRight: true),
      const TableColumnSpec(label: 'Drifted', width: FixedColumnWidth(100), alignRight: true),
      const TableColumnSpec(label: 'Not Applicable', width: FixedColumnWidth(120), alignRight: true),
      const TableColumnSpec(label: 'Error', width: FixedColumnWidth(90), alignRight: true),
      const TableColumnSpec(label: 'Not Reported', width: FixedColumnWidth(110), alignRight: true),
    ];

/// The cells under [complianceColumns]. Drifted and Error are highlighted when not zero; those are
/// the numbers somebody acts on.
List<Widget> complianceCells(ComplianceCounts counts) => [
      CountBadge(counts.compliant),
      CountBadge(counts.drifted, alert: counts.drifted > 0),
      CountBadge(counts.notApplicable),
      CountBadge(counts.error, alert: counts.error > 0),
      CountBadge(counts.notReported),
    ];

/// The shape `BaselineItemRules` accepts for an `outlook-signature` item, shown in the import dialog since
/// items are authored as JSON. The signature name is a placeholder.
const outlookSignatureItemExample =
    r'{"key": "outlook.signature", "kind": "outlook-signature", "scope": "user", "hive": "HKCU", '
    r'"path": "Software\\Microsoft\\Office\\16.0\\Outlook", "valueName": "", "mode": "enforce", '
    r'"signatureName": "Example Signature"}';

/// The shape `BaselineItemRules` accepts for a `bitlocker` item (IP-1159), with both data fields at their defaults:
/// `suspendedDays` (1 to 30) and `encryptionMethod` (`xts-aes-128` or `xts-aes-256`).
final bitLockerItemExample = '{"key": "disk.bitlocker", "kind": "bitlocker", "scope": "machine", "hive": "HKLM", '
    r'"path": "SOFTWARE\\Policies\\Microsoft\\FVE", "valueName": "", '
    '"data": "${BitLockerItemData.defaults.wire}", "mode": "audit"}';

/// Asks for pasted JSON and hands it to [onImport]. The server validates it; a body it refuses comes
/// back as the screen's error.
Future<void> showImportDialog(
  BuildContext context, {
  required String title,
  required ValueChanged<String> onImport,
}) async {
  final controller = TextEditingController();
  final json = await showDialog<String>(
    context: context,
    builder: (dialogContext) => AlertDialog(
      backgroundColor: dialogContext.palette.surface,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(6),
        side: BorderSide(color: dialogContext.palette.border),
      ),
      title: Text(title, style: Theme.of(dialogContext).textTheme.titleLarge),
      content: SizedBox(
        width: 720,
        child: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            const HintText(
              'A JSON object with "name" and "items". Every version starts unsigned; nothing reaches a '
              'device until somebody reviews and signs it.',
            ),
            const SizedBox(height: 8),
            const HintText(
              'An Outlook signature item (at most one per version) is sent as written: per user, judged '
              'once for each person signed in, and enforce writes only the signature files and Outlook\'s '
              'default-signature values.',
            ),
            const SizedBox(height: 4),
            const CodeText(outlookSignatureItemExample, size: 11.5),
            const SizedBox(height: 8),
            const HintText(
              'A BitLocker item (at most one per version) checks that the system drive is encrypted and its '
              'recovery key is held by Kintsugi. Its data has two fields: suspendedDays (1 to 30, default 3), how '
              'long protection may stay suspended with no restart count before enforce resumes it, and '
              'encryptionMethod (xts-aes-128, the default, or xts-aes-256). Enforce turns BitLocker on only after the '
              'key is escrowed, and never resumes a suspension Windows will end at a restart. It encrypts used space '
              'only, as Windows does by itself: on a PC in use for years, free space can still hold old deleted files '
              'in plaintext until something writes over them.',
            ),
            const SizedBox(height: 4),
            CodeText(bitLockerItemExample, size: 11.5),
            const SizedBox(height: 12),
            KintsugiTextField(controller: controller, minLines: 12, maxLines: 20, hintText: '{"name": ..., "items": [...]}'),
          ],
        ),
      ),
      actions: [
        SecondaryButton(label: 'Cancel', onPressed: () => Navigator.of(dialogContext).pop()),
        PrimaryButton(label: 'Import', onPressed: () => Navigator.of(dialogContext).pop(controller.text)),
      ],
    ),
  );
  controller.dispose();

  if (json != null && json.trim().isNotEmpty) onImport(json);
}
