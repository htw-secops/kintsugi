import 'dart:async';

import 'package:flutter/material.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/platform/page_navigator.dart';
import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/status_chip.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/host.dart';
import '../../domain/entities/host_exploited.dart';
import '../../domain/entities/security_agent_install.dart';
import '../../domain/usecases/host_usecases.dart';
import 'host_location_section.dart';
import 'host_os_update.dart';
import 'host_server_patching.dart';
import 'hosts_format.dart';

/// What an administrator can do to a host from its details panel.
enum HostPanelAction { terminal, connect, remove, hostPage }

/// Opens the right-hand details panel for [host].
///
/// A sliding panel rather than a page: the table stays where it was underneath, so looking at one host
/// never costs the filters and the scroll position the administrator had. [onAction] is called *after*
/// the panel has closed, so whatever it does (navigate, ask to confirm a removal) starts from the page.
Future<void> showHostDetails(
  BuildContext context, {
  required HostSummary host,
  required void Function(HostPanelAction action) onAction,
}) async {
  final action = await showGeneralDialog<HostPanelAction>(
    context: context,
    barrierDismissible: true,
    barrierLabel: 'Close details',
    barrierColor: Colors.black.withValues(alpha: 0.45),
    transitionDuration: const Duration(milliseconds: 160),
    pageBuilder: (dialogContext, _, _) => Align(
      alignment: Alignment.centerRight,
      child: SizedBox(width: 440, height: double.infinity, child: HostDetailsPanel(host: host)),
    ),
    transitionBuilder: (context, animation, _, child) => SlideTransition(
      position: Tween(begin: const Offset(1, 0), end: Offset.zero)
          .animate(CurvedAnimation(parent: animation, curve: Curves.easeOutCubic)),
      child: child,
    ),
  );
  if (action != null) onAction(action);
}

/// The details of one host: its facts, and the person it is assigned to.
///
/// **The person is shown as the short name only until Reveal is pressed.** The list the server sends
/// never carries the full name or the email; pressing Reveal asks for them with one request, which the
/// server records on the host's activity timeline with the administrator's name. That timeline is
/// pruned by the host activity retention setting and goes with the host when it is removed, so the
/// panel says "activity timeline", never "audit log". The request is made on the press and never
/// earlier, never twice for one panel, and never to pre-load.
class HostDetailsPanel extends StatefulWidget {
  const HostDetailsPanel({super.key, required this.host});

  final HostSummary host;

  @override
  State<HostDetailsPanel> createState() => _HostDetailsPanelState();
}

class _HostDetailsPanelState extends State<HostDetailsPanel> {
  AssignedPerson? _revealed;
  String? _revealedAt;
  bool _revealing = false;
  bool _clearing = false;

  /// The person was removed from this panel. The list behind it still has the old short name until its
  /// next poll, so the panel goes by this rather than by [HostSummary.hasAssignedPerson].
  bool _cleared = false;
  String? _error;

  /// Maintenance mode as this panel last set it. The list behind the panel has the old state until its next poll,
  /// so once a button here has been pressed the panel goes by this rather than by the [HostSummary].
  bool? _maintenance;
  bool _savingMaintenance = false;

  Future<void> _startMaintenance() async {
    final choice = await showDialog<_MaintenanceChoice>(
      context: context,
      builder: (_) => const _MaintenanceDialog(),
    );
    if (choice == null || !mounted) return;
    await _saveMaintenance(
      () => locator<SetHostMaintenance>().start(
        widget.host.id,
        until: choice.hours == null ? null : DateTime.now().toUtc().add(Duration(hours: choice.hours!)),
        reason: choice.reason,
      ),
      on: true,
    );
  }

  Future<void> _endMaintenance() =>
      _saveMaintenance(() => locator<SetHostMaintenance>().end(widget.host.id), on: false);

  Future<void> _saveMaintenance(Future<void> Function() call, {required bool on}) async {
    setState(() {
      _savingMaintenance = true;
      _error = null;
    });
    try {
      await call();
      if (mounted) setState(() => _maintenance = on);
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = 'Could not change maintenance mode: ${error.message}');
    } finally {
      if (mounted) setState(() => _savingMaintenance = false);
    }
  }

  Future<void> _reveal() async {
    setState(() {
      _revealing = true;
      _error = null;
    });
    try {
      final person = await locator<RevealAssignedPerson>()(widget.host.id);
      if (!mounted) return;
      setState(() {
        _revealed = person;
        _revealedAt = DateFormat('HH:mm').format(DateTime.now());
      });
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = 'Could not reveal: ${error.message}');
    } finally {
      if (mounted) setState(() => _revealing = false);
    }
  }

  Future<void> _clear() async {
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (dialogContext) => AlertDialog(
        backgroundColor: dialogContext.palette.surface,
        shape: RoundedRectangleBorder(
          borderRadius: BorderRadius.circular(6),
          side: BorderSide(color: dialogContext.palette.border),
        ),
        title: Text('Remove the name and email?', style: Theme.of(dialogContext).textTheme.titleLarge),
        content: const HintText(
          "They are deleted from Kintsugi for this host, and the removal is recorded on the host's activity "
          'timeline with your name. An import with the name or email ticked can bring them back.',
        ),
        actions: [
          SecondaryButton(
            key: const Key('clear-person-cancel'),
            label: 'Cancel',
            onPressed: () => Navigator.of(dialogContext).pop(false),
          ),
          PrimaryButton(
            key: const Key('clear-person-confirm'),
            label: 'Remove',
            onPressed: () => Navigator.of(dialogContext).pop(true),
          ),
        ],
      ),
    );
    if (confirmed != true || !mounted) return;

    setState(() {
      _clearing = true;
      _error = null;
    });
    try {
      await locator<ClearAssignedPerson>()(widget.host.id);
      if (!mounted) return;
      setState(() {
        _cleared = true;
        _revealed = null;
      });
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = 'Could not remove: ${error.message}');
    } finally {
      if (mounted) setState(() => _clearing = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final host = widget.host;
    final revealed = _revealed;

    return Material(
      color: palette.surface,
      shape: Border(left: BorderSide(color: palette.border)),
      child: SingleChildScrollView(
        padding: const EdgeInsets.fromLTRB(22, 20, 22, 24),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Row(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(host.hostname, style: AppTheme.label(color: palette.text, size: 15,)),
                      const SizedBox(height: 3),
                      HintText([
                        if (host.model != null) host.model!,
                        if (host.operatingSystem != null) host.operatingSystem!,
                      ].join(' · ')),
                    ],
                  ),
                ),
                IconButton(
                  key: const Key('details-close'),
                  tooltip: 'Close',
                  onPressed: () => Navigator.of(context).pop(),
                  icon: const Icon(Icons.close),
                ),
              ],
            ),
            const SizedBox(height: 16),
            _Section(
              title: 'Device',
              children: [
                _Fact(label: 'Hostname', value: host.hostname, copy: true, copyKey: const Key('details-copy-hostname')),
                _Fact(label: 'Serial', value: host.serialNumber, copy: true, copyKey: const Key('details-copy-serial')),
                if (hostWarrantyText(host) case final warranty?) _Fact(label: 'Warranty', value: warranty),
                _Fact(label: 'Department', value: host.department),
                _Fact(label: 'Location', value: host.location),
                _Fact(
                  label: 'Health',
                  child: Row(
                    children: [
                      StatusChip(host.health.label, statusKey: hostHealthChipKey(host.health)),
                      if (host.healthReason != null) ...[
                        const SizedBox(width: 8),
                        Flexible(child: HintText(host.healthReason!)),
                      ],
                      if (host.unstable) ...[
                        const SizedBox(width: 8),
                        const UnstableBadge(),
                      ],
                    ],
                  ),
                ),
                _Fact(
                  label: 'Last uptime',
                  value: host.isConnected ? 'Connected' : hostRelativeAgo(host.lastSeenUtc),
                ),
                // What the table has no column for any more. The OS update state is the old column's
                // own chip, latest-version text and restart tag.
                _Fact(label: 'OS update', child: HostOsUpdate(host: host)),
                // Only while Windows Update offers this PC no upgrade up to the target release (IP-1125).
                if (host.windowsUpgrade != null) _Fact(label: 'Windows upgrade', value: host.windowsUpgrade),
                // Only when the agent said, as with the tray app: null is an agent too old to report it.
                if (host.diskEncryption != null)
                  _Fact(label: 'Disk encryption', child: _DiskEncryption(host.diskEncryption!, notEscrowed: host.recoveryKeyEscrow == RecoveryKeyEscrow.missing)),
                _Fact(label: 'IP address', value: host.ipAddress, mono: true),
                _Fact(label: 'Agent version', value: host.agentVersion),
                // One row per security tool the agent checked, whatever the brand: status, sensor version, last check.
                for (final tool in host.securityTools)
                  _Fact(label: securityToolName(tool.provider), child: _SecurityTool(tool)),
                // Only when the agent said: an unknown here is a Mac, a Linux host or an older Windows agent,
                // not a missing tray, so "Not set yet" would mislead.
                if (host.trayRunning != null)
                  _Fact(label: 'Tray app', value: host.trayRunning! ? 'Running' : 'Not running for the signed-in user'),
                host.failedPatchCount > 0
                    ? _Fact(
                        label: 'Failed patches',
                        child: FailedPatchesLink(hostname: host.hostname, text: '${host.failedPatchCount}'),
                      )
                    : const _Fact(label: 'Failed patches', value: '0'),
                _Fact(label: 'App updates', value: '${host.appUpdatesAvailableCount}'),
                _Fact(label: 'CVEs not fixed', value: '${host.unpatchedCveCount}'),
                _Fact(label: 'CVEs up to date', value: '${host.patchedCveCount}'),
              ],
            ),
            if (host.asset != null) ...[
              const SizedBox(height: 12),
              _AssetSection(
                asset: host.asset!,
                // The holder is the host's assigned person: shown short, or as revealed below, never fetched here.
                holder: _cleared ? null : (revealed?.name ?? host.assignedShortName),
              ),
            ],
            // A server's patch mode, window and Do now (IP-1130). An end-user device is patched by its own cycle and has none.
            if (host.role == HostRole.server) ...[
              const SizedBox(height: 12),
              _Section(title: 'Patching', children: [ServerPatchingControls(host: host)]),
            ],
            const SizedBox(height: 12),
            _Section(
              title: 'Maintenance mode',
              children: [
                if (_maintenance ?? host.inMaintenance) ...[
                  HintText(
                    _maintenance == null && host.maintenanceUntilUtc != null
                        ? 'In maintenance until ${DateFormat('d MMM HH:mm').format(host.maintenanceUntilUtc!.toLocal())}. '
                            'Kintsugi gives this device no patch work and refuses Patch now. It stays on and keeps checking in. '
                            'Operating-system updates, baselines and agent updates still run.'
                        : 'In maintenance. Kintsugi gives this device no patch work and refuses Patch now. '
                            'It stays on and keeps checking in. Operating-system updates, baselines and agent updates still run.',
                  ),
                  if (_maintenance == null && host.maintenanceReason != null) _Fact(label: 'Reason', value: host.maintenanceReason),
                  const SizedBox(height: 8),
                  SecondaryButton(
                    key: const Key('maintenance-end'),
                    label: _savingMaintenance ? 'Ending…' : 'End maintenance',
                    onPressed: _savingMaintenance ? null : _endMaintenance,
                  ),
                ] else ...[
                  const HintText(
                    'Use it while a device is being fixed. Kintsugi stops giving it patch work and refuses Patch now. '
                    'The device stays on and keeps checking in.',
                  ),
                  const SizedBox(height: 8),
                  SecondaryButton(
                    key: const Key('maintenance-start'),
                    label: _savingMaintenance ? 'Starting…' : 'Start maintenance',
                    onPressed: _savingMaintenance ? null : _startMaintenance,
                  ),
                ],
              ],
            ),
            const SizedBox(height: 12),
            _Section(title: 'Location', children: [HostLocationSection(hostId: host.id)]),
            const SizedBox(height: 12),
            _KevSection(hostId: host.id),
            const SizedBox(height: 12),
            _SecurityInstallSection(hostId: host.id),
            _Section(
              title: 'Assigned person',
              badge: const StatusChip('Admins only', statusKey: 'update-available'),
              children: [
                if (!host.hasAssignedPerson || _cleared) ...[
                  const _Fact(label: 'Name'),
                  const _Fact(label: 'Email'),
                  Padding(
                    padding: const EdgeInsets.only(top: 8),
                    child: HintText(_cleared
                        ? 'The name and email were removed. The list shows it after its next refresh.'
                        : 'No name or email has been imported for this host. They are optional and '
                            'off by default when importing.'),
                  ),
                ] else ...[
                  _Fact(
                    label: 'Name',
                    value: revealed != null ? revealed.name : host.assignedShortName,
                    copy: revealed?.name != null,
                    copyKey: const Key('details-copy-name'),
                  ),
                  _Fact(
                    label: 'Email',
                    value: revealed != null ? revealed.email : '••••••@••••••',
                    mono: revealed == null,
                    copy: revealed?.email != null,
                    copyKey: const Key('details-copy-email'),
                  ),
                  const SizedBox(height: 8),
                  Wrap(
                    spacing: 8,
                    runSpacing: 8,
                    children: [
                      if (revealed == null)
                        SecondaryButton(
                          key: const Key('reveal-person'),
                          label: 'Reveal name and email',
                          busy: _revealing,
                          onPressed: _reveal,
                        ),
                      SecondaryButton(
                        key: const Key('clear-person'),
                        label: 'Remove name and email',
                        busy: _clearing,
                        onPressed: _clear,
                      ),
                    ],
                  ),
                  if (_error != null)
                    Padding(
                      padding: const EdgeInsets.only(top: 8),
                      child: Text(_error!, style: TextStyle(color: palette.red)),
                    ),
                  Padding(
                    padding: const EdgeInsets.only(top: 8),
                    child: HintText(
                      revealed != null
                          ? "Revealed at $_revealedAt. Recorded on this host's activity timeline with your name."
                          : 'Only the first name and the initial of the surname are shown. The full name and '
                              'the email stay hidden until you reveal them, and every reveal is recorded on this '
                              "host's activity timeline with your name.",
                    ),
                  ),
                ],
              ],
            ),
            const SizedBox(height: 16),
            Wrap(
              spacing: 8,
              runSpacing: 8,
              crossAxisAlignment: WrapCrossAlignment.center,
              children: [
                _ActionsMenu(host: host),
                SecondaryButton(
                  key: const Key('details-host-page'),
                  label: 'Open host page',
                  onPressed: () => Navigator.of(context).pop(HostPanelAction.hostPage),
                ),
              ],
            ),
          ],
        ),
      ),
    );
  }
}

/// One button that opens a small menu of what can be done to the host. Terminal, Connect and Remove
/// are behind it rather than three buttons side by side, so none is pressed by mistake; Remove sits
/// apart, in red.
class _ActionsMenu extends StatelessWidget {
  const _ActionsMenu({required this.host});

  final HostSummary host;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;

    return PopupMenuButton<HostPanelAction>(
      key: const Key('details-actions'),
      tooltip: 'Actions',
      color: palette.surface,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(6),
        side: BorderSide(color: palette.border),
      ),
      onSelected: (action) => Navigator.of(context).pop(action),
      itemBuilder: (context) => [
        const PopupMenuItem(value: HostPanelAction.terminal, child: Text('Open terminal')),
        const PopupMenuItem(value: HostPanelAction.connect, child: Text('Connect')),
        const PopupMenuDivider(),
        PopupMenuItem(
          value: HostPanelAction.remove,
          enabled: !host.removalRequested,
          child: Text('Remove host', style: TextStyle(color: palette.red)),
        ),
      ],
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 12),
        decoration: BoxDecoration(
          border: Border.all(color: palette.action),
          borderRadius: BorderRadius.circular(4),
          color: palette.accentWash(0.08),
        ),
        // An icon rather than a "▾" in the label: the display font has no such glyph, so it drew as an empty box in
        // a real browser (no widget test can see that, because tests draw every glyph as a box).
        child: Row(
          mainAxisSize: MainAxisSize.min,
          children: [
            Text('ACTIONS', style: AppTheme.label(color: palette.action, size: 10.5,)),
            const SizedBox(width: 4),
            Icon(Icons.arrow_drop_down, size: 18, color: palette.action),
          ],
        ),
      ),
    );
  }
}

/// The system volume's encryption. Off is red and Suspended amber, the panel's problem and warning colours,
/// because either means a lost device's disk can be read; a value a newer agent sends is shown as it came.
class _DiskEncryption extends StatelessWidget {
  const _DiskEncryption(this.state, {this.notEscrowed = false});

  final String state;

  /// BitLocker is on or suspended and Kintsugi holds no current recovery key for this PC (IP-1158).
  final bool notEscrowed;

  @override
  Widget build(BuildContext context) {
    final (chip, hint) = switch (state) {
      'on' => (const StatusChip('On', statusKey: 'up-to-date'), null),
      'off' => (const StatusChip('Off', statusKey: 'patch-failed'), 'The system volume is not encrypted.'),
      'suspended' => (const StatusChip('Suspended', statusKey: 'update-available'), 'Encrypted, but protection is suspended.'),
      'unknown' => (const StatusChip('Unknown', statusKey: 'unknown'), 'The agent could not tell.'),
      final other => (StatusChip(other, statusKey: 'unknown'), null),
    };
    return Row(
      key: const Key('details-disk-encryption'),
      children: [
        chip,
        if (notEscrowed) ...[
          const SizedBox(width: 8),
          const StatusChip('Key not escrowed', key: Key('details-key-not-escrowed'), statusKey: 'patch-failed'),
        ],
        if (hint != null) ...[const SizedBox(width: 8), Flexible(child: HintText(hint))],
      ],
    );
  }
}

/// What the asset register says about this host. Its checks come first and are drawn **exactly as the
/// register sent them**: the client never works one out, so a rule lives in one place, the register.
/// Links open in a new tab through [PageNavigator], like every other link out of this app.
class _AssetSection extends StatelessWidget {
  const _AssetSection({required this.asset, required this.holder});

  final HostAsset asset;

  /// The host's assigned person as the panel already shows it (short name, or revealed under Assigned
  /// person). The register writes its holder there, so there is no second personal-data path here.
  final String? holder;

  static final _day = DateFormat('d MMM yyyy');

  static String? _date(DateTime? day) => day == null ? null : _day.format(day);

  static void _open(String url) => locator<PageNavigator>().openInNewTab(url);

  /// "Claim · Waiting for approval · since 28 Nov 2026": status only, nothing here acts on it.
  static String _workflowLine(AssetWorkflow flow) => [
        flow.kind[0].toUpperCase() + flow.kind.substring(1),
        flow.state,
        if (flow.since != null) 'since ${_date(flow.since)}',
      ].nonNulls.join(' · ');

  @override
  Widget build(BuildContext context) {
    final status = [asset.status, if (asset.statusSince != null) 'since ${_date(asset.statusSince)}'].nonNulls.join(' · ');
    final received = asset.receivedAtUtc;

    return _Section(
      title: 'Asset',
      children: [
        for (final check in asset.checks)
          Padding(
            padding: const EdgeInsets.only(bottom: 6),
            child: Row(
              children: [
                Tooltip(
                  message: check.label,
                  child: StatusChip(check.tag, key: Key('asset-check-${check.key}'), statusKey: 'update-available'),
                ),
                const SizedBox(width: 8),
                Flexible(child: HintText(check.label)),
              ],
            ),
          ),
        _Fact(label: 'Asset tag', value: asset.assetTag, copy: true, copyKey: const Key('details-copy-asset-tag')),
        _Fact(label: 'Status', value: status.isEmpty ? null : status),
        _Fact(label: 'Holder', value: holder),
        _Fact(label: 'Site', value: asset.site),
        _Fact(label: 'Office', value: asset.office),
        _Fact(label: 'Office leader', value: asset.officeLeaderShortName),
        _Fact(label: 'Device type', value: asset.deviceType),
        _Fact(label: 'Refresh due', value: _date(asset.refreshDue)),
        _Fact(label: 'Warranty end', value: _date(asset.warrantyEnd)),
        if (asset.workflows.isNotEmpty)
          _Fact(
            label: 'Open requests',
            child: Padding(
              padding: const EdgeInsets.symmetric(vertical: 6),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  for (final flow in asset.workflows)
                    flow.url == null
                        ? Text(_workflowLine(flow))
                        : LinkText(label: _workflowLine(flow), onTap: () => _open(flow.url!)),
                ],
              ),
            ),
          ),
        if (asset.assetUrl != null || asset.registerUrl != null)
          Padding(
            padding: const EdgeInsets.only(top: 8),
            child: Wrap(
              spacing: 16,
              runSpacing: 6,
              children: [
                if (asset.assetUrl != null)
                  LinkText(key: const Key('asset-record-link'), label: 'Asset record', onTap: () => _open(asset.assetUrl!)),
                if (asset.registerUrl != null)
                  LinkText(key: const Key('asset-register-link'), label: 'Asset register', onTap: () => _open(asset.registerUrl!)),
              ],
            ),
          ),
        if (received != null)
          Padding(
            padding: const EdgeInsets.only(top: 8),
            child: HintText(
              'Kintsugi last received this from the asset register at '
              '${DateFormat('d MMM yyyy, HH:mm').format(received.toLocal())}.',
            ),
          ),
      ],
    );
  }
}

class _Section extends StatelessWidget {
  const _Section({required this.title, required this.children, this.badge});

  final String title;
  final Widget? badge;
  final List<Widget> children;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;

    return Container(
      padding: const EdgeInsets.fromLTRB(14, 12, 14, 12),
      decoration: BoxDecoration(
        border: Border.all(color: palette.border),
        borderRadius: BorderRadius.circular(6),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Row(
            children: [
              Text(title.toUpperCase(), style: AppTheme.label(color: palette.muted, size: 9.5,)),
              if (badge != null) ...[const SizedBox(width: 10), badge!],
            ],
          ),
          const SizedBox(height: 6),
          ...children,
        ],
      ),
    );
  }
}

class _Fact extends StatelessWidget {
  const _Fact({required this.label, this.value, this.child, this.copy = false, this.copyKey, this.mono = false});

  final String label;
  final String? value;
  final Widget? child;
  final bool copy;
  final Key? copyKey;
  final bool mono;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final text = value;

    return Container(
      constraints: const BoxConstraints(minHeight: 34),
      decoration: BoxDecoration(border: Border(top: BorderSide(color: palette.border))),
      child: Row(
        children: [
          SizedBox(width: 108, child: Text(label, style: Theme.of(context).textTheme.bodySmall)),
          Expanded(
            child: child ??
                (text == null
                    ? const HintText('Not set yet')
                    : Text(text, style: mono ? AppTheme.mono(color: palette.text, size: 13) : null)),
          ),
          if (copy && text != null)
            IconButton(
              key: copyKey,
              tooltip: 'Copy ${label.toLowerCase()}',
              onPressed: () => copyHostValue(context, text),
              iconSize: 15,
              color: palette.muted,
              constraints: const BoxConstraints(minWidth: 28, minHeight: 28),
              padding: EdgeInsets.zero,
              visualDensity: VisualDensity.compact,
              icon: const Icon(Icons.copy_outlined),
            ),
        ],
      ),
    );
  }
}

/// What the administrator chose: how long (null is until they end it) and an optional reason.
class _MaintenanceChoice {
  const _MaintenanceChoice(this.hours, this.reason);

  final int? hours;
  final String? reason;
}

class _MaintenanceDialog extends StatefulWidget {
  const _MaintenanceDialog();

  @override
  State<_MaintenanceDialog> createState() => _MaintenanceDialogState();
}

class _MaintenanceDialogState extends State<_MaintenanceDialog> {
  static const _durations = <(String, int?)>[
    ('1 hour', 1),
    ('4 hours', 4),
    ('1 day', 24),
    ('7 days', 168),
    ('Until I end it', null),
  ];

  final _reason = TextEditingController();
  int? _hours = 24;

  @override
  void dispose() {
    _reason.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    return AlertDialog(
      backgroundColor: palette.surface,
      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(6), side: BorderSide(color: palette.border)),
      title: Text('Start maintenance mode', style: Theme.of(context).textTheme.titleLarge),
      content: SizedBox(
        width: 380,
        child: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            const HintText('How long should it last? It ends by itself, so a device is not forgotten.'),
            const SizedBox(height: 10),
            Wrap(
              spacing: 8,
              runSpacing: 8,
              children: [
                for (final (label, hours) in _durations)
                  ChoiceChip(
                    key: Key('maintenance-duration-${hours ?? 'open'}'),
                    label: Text(label),
                    selected: _hours == hours,
                    onSelected: (_) => setState(() => _hours = hours),
                  ),
              ],
            ),
            const SizedBox(height: 14),
            TextField(
              key: const Key('maintenance-reason'),
              controller: _reason,
              maxLength: 500,
              decoration: const InputDecoration(labelText: 'Reason (optional)'),
            ),
          ],
        ),
      ),
      actions: [
        SecondaryButton(
          key: const Key('maintenance-cancel'),
          label: 'Cancel',
          onPressed: () => Navigator.of(context).pop(),
        ),
        PrimaryButton(
          key: const Key('maintenance-confirm'),
          label: 'Start',
          onPressed: () => Navigator.of(context).pop(
            _MaintenanceChoice(_hours, _reason.text.trim().isEmpty ? null : _reason.text.trim()),
          ),
        ),
      ],
    );
  }
}

/// The known-exploited CVEs that CISA's list or VulnCheck's names and that Kintsugi finds open on this device: the installed
/// application or operating system version is in the affected range. A read-only look: it loads when the panel opens and
/// changes nothing. Shows nothing when the app has no such source wired in, and says so quietly when the load fails.
class _KevSection extends StatefulWidget {
  const _KevSection({required this.hostId});

  final String hostId;

  @override
  State<_KevSection> createState() => _KevSectionState();
}

class _KevSectionState extends State<_KevSection> {
  Future<HostExploited>? _load;
  Timer? _expiry;

  @override
  void initState() {
    super.initState();
    _read();
  }

  @override
  void didUpdateWidget(_KevSection oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (widget.hostId != oldWidget.hostId) _read();
  }

  void _read() {
    _expiry?.cancel();
    final id = widget.hostId;
    _load = locator.isRegistered<GetHostExploited>() ? _readFor(id) : null;
  }

  Future<HostExploited> _readFor(String id) async {
    final result = await locator<GetHostExploited>()(id);
    final now = DateTime.now();
    if (mounted && widget.hostId == id && result.currentAt(now)) {
      _expiry = Timer(result.validUntilUtc!.difference(now), () {
        if (mounted) setState(_read);
      });
    }
    return result;
  }

  @override
  void dispose() {
    _expiry?.cancel();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final load = _load;
    if (load == null) return const SizedBox.shrink();
    return FutureBuilder<HostExploited>(
      key: ObjectKey(load),
      future: load,
      builder: (context, snapshot) {
        if (snapshot.hasError) {
          return const _Section(
            title: 'Known-exploited vulnerabilities',
            children: [HintText('Could not load the known-exploited vulnerabilities for this device.')],
          );
        }
        final data = snapshot.data;
        if (data == null) {
          return const _Section(title: 'Known-exploited vulnerabilities', children: [HintText('Loading…')]);
        }
        final current = data.currentAt(DateTime.now());
        final items = data.items.where((i) => current || !i.listedBy.contains('cisa')).toList();
        // A finding Ubuntu says does not affect this release stays listed but is not something a patch could fix.
        final cisa = items.where((i) => i.listedBy.contains('cisa') && i.vendorVerdict?.notAffected != true).length;
        return _Section(
          title: 'Known-exploited vulnerabilities',
          badge: cisa == 0 ? null : StatusChip('$cisa CISA KEVs', statusKey: 'update-available'),
          children: [
            if (!current)
              const HintText('Current CISA detections are unavailable. VulnCheck-only matches are listed separately.')
            else if (data.kevPartial)
              const HintText('CISA coverage is incomplete. Other detections may be missing.')
            else if (items.isEmpty)
              const HintText('No current matches were found for this device.'),
            // Only a newer release clears these (IP-1341). Report only: nothing here runs an upgrade.
            if (data.releaseUpgrade != null)
              _Fact(
                label: 'Release upgrade needed',
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(data.releaseUpgrade!.summary),
                    for (final line in data.releaseUpgrade!.cves) HintText(line),
                    const HintText('Report only: Kintsugi never runs a release upgrade.'),
                  ],
                ),
              ),
            for (final item in items)
              _Fact(
                label: item.cve,
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(_exploitedHeadline(item)),
                    if (item.installedVersion != null) HintText('Installed ${item.installedVersion}'),
                    if (item.vendorVerdict != null) ...[
                      Text(item.vendorVerdict!.line),
                      if (item.vendorVerdict!.hint case final hint?) HintText(hint),
                    ],
                    if (item.neededByLine() case final needed?) HintText(needed),
                    if (item.detectedUtc != null)
                      HintText('First detected on this device ${DateFormat('d MMM yyyy HH:mm').format(item.detectedUtc!.toLocal())}'),
                    HintText(_exploitedListing(item)),
                  ],
                ),
              ),
          ],
        );
      },
    );
  }
}

/// One line for a CVE: the product the list names, else its name, else a plain note.
String _exploitedHeadline(HostExploitedItem item) {
  final product = [item.vendor, item.product].whereType<String>().where((p) => p.isNotEmpty).join(' ');
  if (product.isNotEmpty) return product;
  return item.name ?? 'Product not named';
}

/// Who listed it and when, so nobody wonders where an entry came from.
String _exploitedListing(HostExploitedItem item) {
  final who = item.listedBy.map((l) => l == 'cisa' ? 'CISA' : 'VulnCheck').join(' and ');
  final when = item.listedUtc == null ? '' : ' on ${DateFormat('d MMM yyyy').format(item.listedUtc!.toLocal())}';
  return who.isEmpty ? 'Listed as exploited.' : 'Listed by $who$when.';
}

const _installHeadlines = {
  'queued': 'Waiting to install',
  'prechecks_failed': 'Not installed: this device did not pass the checks',
  'installing': 'Installing',
  'installed': 'Installed, waiting for CrowdStrike to confirm',
  'verified': 'Installed and confirmed',
  'failed': 'Install failed',
};

const _installReasons = {
  'unsupported_os': 'This operating system is not supported.',
  'unsupported_architecture': 'This processor type is not supported.',
  'unsupported_distro': 'This Linux version is not supported.',
  'unsupported_kernel': 'This Linux kernel is not supported.',
  'low_disk': 'Not enough free disk space.',
  'conflicting_agent': 'Another security agent is already installed.',
  'mdm_profile_missing': 'The required management profile is missing.',
  'hash_mismatch': 'The downloaded installer did not match its checksum.',
  'signature_invalid': 'The installer was not signed by CrowdStrike.',
  'download_failed': 'The installer could not be downloaded.',
  'install_failed': 'The installer failed.',
  'installer_timeout': 'The installer took too long.',
  'verification_timeout': 'CrowdStrike did not confirm the install in time.',
  'sensor_stopped': 'The CrowdStrike sensor is stopped.',
  'sensor_degraded': 'The CrowdStrike sensor is running but not healthy.',
  'sensor_unknown': 'The CrowdStrike sensor state is unknown.',
};

/// The device's security agent install attempts, newest first. A read-only look that loads when the panel opens.
/// Shows nothing when there are none, when the load fails, or when the app has no such source wired in.
class _SecurityInstallSection extends StatefulWidget {
  const _SecurityInstallSection({required this.hostId});

  final String hostId;

  @override
  State<_SecurityInstallSection> createState() => _SecurityInstallSectionState();
}

class _SecurityInstallSectionState extends State<_SecurityInstallSection> {
  Future<List<SecurityAgentInstall>>? _load;

  @override
  void initState() {
    super.initState();
    if (locator.isRegistered<GetHostSecurityAgentInstalls>()) {
      _load = locator<GetHostSecurityAgentInstalls>()(widget.hostId);
    }
  }

  @override
  Widget build(BuildContext context) {
    final load = _load;
    if (load == null) return const SizedBox.shrink();
    final palette = Theme.of(context).extension<KintsugiPalette>()!;
    final epoch = DateTime.fromMillisecondsSinceEpoch(0);
    return FutureBuilder<List<SecurityAgentInstall>>(
      future: load,
      builder: (context, snapshot) {
        final data = snapshot.data;
        if (data == null || data.isEmpty) return const SizedBox.shrink();
        final rows = [...data]..sort((a, b) => (b.createdAtUtc ?? epoch).compareTo(a.createdAtUtc ?? epoch));
        return Padding(
          padding: const EdgeInsets.only(bottom: 12),
          child: _Section(
            title: 'Security agent install',
            children: [
              for (final job in rows)
                _Fact(
                  label: '${job.provider} ${job.version}',
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        _installHeadlines[job.status] ?? job.status,
                        style: TextStyle(
                          color: job.status == 'failed' || job.status == 'prechecks_failed' ? palette.red : null,
                        ),
                      ),
                      if (job.reason != null) HintText(_installReasons[job.reason] ?? job.reason!),
                      HintText('Attempts: ${job.attempts}'),
                      if (job.flaggedForIt) const StatusChip('Needs IT attention', statusKey: 'patch-failed'),
                      if (job.error != null)
                        Text(
                          job.error!,
                          maxLines: 3,
                          overflow: TextOverflow.ellipsis,
                          style: Theme.of(context).textTheme.bodySmall,
                        ),
                    ],
                  ),
                ),
            ],
          ),
        );
      },
    );
  }
}


/// "crowdstrike_falcon" reads as "CrowdStrike Falcon". A brand not listed here shows its id with spaces, so a new tool
/// needs no change to show up.
String securityToolName(String provider) => switch (provider) {
      'crowdstrike_falcon' => 'CrowdStrike Falcon',
      _ => provider.replaceAll('_', ' '),
    };

class _SecurityTool extends StatelessWidget {
  const _SecurityTool(this.tool);

  final SecurityTool tool;

  @override
  Widget build(BuildContext context) {
    final label = switch (tool.status) {
      'ok' => 'Running',
      'stopped' => 'Stopped',
      'missing' => 'Not installed',
      'degraded' => 'Running, with a problem',
      _ => 'Unknown',
    };
    final parts = [
      label,
      if (tool.version != null) 'sensor ${tool.version}',
      if (tool.checkedUtc != null) 'checked ${hostRelativeAgo(tool.checkedUtc)}',
    ];
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Text(parts.join(' · ')),
        if (tool.statusReason != null) HintText(tool.statusReason!.replaceAll('_', ' ')),
        // Only CrowdStrike installs go through Kintsugi, and only when the agent said: null is an older agent.
        if (tool.provider == 'crowdstrike_falcon' && tool.installEnabled != null)
          HintText(tool.installEnabled!
              ? 'CrowdStrike install: allowed on this device'
              : 'CrowdStrike install: not allowed on this device (no switch file)'),
      ],
    );
  }
}
