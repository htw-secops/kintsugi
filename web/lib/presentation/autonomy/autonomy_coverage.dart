import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/platform/page_navigator.dart';
import '../../core/router/app_router.dart';
import '../../core/theme/app_theme.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/fleet_coverage.dart';
import '../../domain/usecases/autonomy_usecases.dart';
import '../hosts/hosts_format.dart';

/// The Autonomy page's "Coverage: CrowdStrike and Snipe-IT" panel (IP-1320): six numbers, and the devices behind each one (the sixth, IP-1343, is the dead agent: online in CrowdStrike, silent in Kintsugi).
///
/// It loads itself, in a request of its own after the page, so a slow Snipe-IT or CrowdStrike read never holds up the patching
/// figures. **It counts servers in the two CrowdStrike numbers**, unlike the rest of this page (IP-1129): "all devices should be in
/// both". The Snipe-IT numbers are end-user devices, because servers are VMs Snipe-IT does not hold. See "Coverage: CrowdStrike
/// and Snipe-IT against Kintsugi" in src/CLAUDE.md.
class CoveragePanel extends StatefulWidget {
  const CoveragePanel({super.key});

  @override
  State<CoveragePanel> createState() => _CoveragePanelState();
}

class _CoveragePanelState extends State<CoveragePanel> {
  FleetCoverage? _data;
  String? _error;

  /// The tile whose list is open, 0 to 5. One at a time.
  int? _open;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load() async {
    try {
      final data = await locator<GetFleetCoverage>()();
      if (mounted) setState(() => _data = data);
    } on ApiException catch (error) {
      if (mounted) setState(() => _error = error.message);
    }
  }

  static const _crowdStrikeHint = 'CrowdStrike device list not read yet: Settings > CrowdStrike';
  static const _snipeHint = 'Snipe-IT not read yet: Settings > Snipe-IT';

  static String _asOf(DateTime? at) => at == null ? '' : ' · as of ${DateFormat('d MMM HH:mm').format(at.toLocal())}';

  List<_Tile> _tiles(FleetCoverage d) {
    final cs = d.crowdStrikeAvailable;
    final sn = d.snipeAvailable;
    return [
      _Tile(
        title: 'In CrowdStrike, not in Kintsugi',
        count: cs ? d.inCrowdStrikeNotKintsugi.count : null,
        hint: cs ? 'seen by CrowdStrike in the last 14 days, servers included${_asOf(d.crowdStrikePulledUtc)}' : _crowdStrikeHint,
      ),
      _Tile(
        title: 'In Kintsugi, not in CrowdStrike',
        count: cs ? d.inKintsugiNotCrowdStrike.count : null,
        hint: cs ? 'no record in CrowdStrike, or not seen for 7+ days, servers included${_asOf(d.crowdStrikePulledUtc)}' : _crowdStrikeHint,
      ),
      _Tile(
        title: 'Not in Snipe-IT',
        count: sn ? d.notInSnipe.count : null,
        hint: sn ? 'end-user devices with no asset of their serial${_asOf(d.snipePulledUtc)}' : _snipeHint,
      ),
      _Tile(
        title: 'Retired but still online',
        count: sn ? d.retiredButOnline.count : null,
        hint: sn ? 'not deployable in Snipe-IT, checked in within 7 days${_asOf(d.snipePulledUtc)}' : _snipeHint,
      ),
      _Tile(
        title: 'Deployed in Snipe-IT, not in Kintsugi',
        count: sn ? d.deployedNotInKintsugi.count : null,
        hint: sn ? 'checked-out PCs with no Kintsugi host${_asOf(d.snipePulledUtc)}' : _snipeHint,
      ),
      _Tile(
        title: 'Online in CrowdStrike, silent in Kintsugi',
        count: cs ? d.onlineInCrowdStrikeSilentInKintsugi.count : null,
        hint: cs ? 'CrowdStrike saw it in the last day, a day or more after it last checked in here${_asOf(d.crowdStrikePulledUtc)}' : _crowdStrikeHint,
      ),
    ];
  }

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final data = _data;
    return KintsugiPanel(
      child: Padding(
        padding: const EdgeInsets.all(14),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text('Coverage: CrowdStrike and Snipe-IT'.toUpperCase(), style: AppTheme.label(color: palette.muted, size: 11)),
            const SizedBox(height: 4),
            const HintText(
              'Every device should be in CrowdStrike, Snipe-IT and Kintsugi. Unlike the figures above, the CrowdStrike numbers count servers.',
            ),
            const SizedBox(height: 12),
            if (data == null)
              HintText(_error ?? 'Loading…', key: const Key('coverage-status'))
            else ...[
              _TileRow(
                tiles: _tiles(data),
                open: _open,
                onTap: (i) => setState(() => _open = _open == i ? null : i),
              ),
              if (_open != null && _tiles(data)[_open!].count != null) ...[
                const SizedBox(height: 12),
                _OpenList(index: _open!, data: data),
              ],
            ],
          ],
        ),
      ),
    );
  }
}

class _Tile {
  const _Tile({required this.title, required this.count, required this.hint});

  final String title;

  /// Null when the data is unavailable: the tile shows "—" and cannot be opened.
  final int? count;
  final String hint;
}

class _TileRow extends StatelessWidget {
  const _TileRow({required this.tiles, required this.open, required this.onTap});

  final List<_Tile> tiles;
  final int? open;
  final void Function(int index) onTap;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;

    Widget tile(int i) {
      final t = tiles[i];
      final color = t.count == null ? palette.muted : (t.count == 0 ? palette.action : palette.amber);
      final body = KintsugiPanel(
        child: Container(
          decoration: open == i ? BoxDecoration(border: Border.all(color: palette.action, width: 1.5), borderRadius: BorderRadius.circular(12)) : null,
          padding: const EdgeInsets.all(14),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(t.count == null ? '—' : NumberFormat.decimalPattern().format(t.count), style: AppTheme.label(color: color, size: 28)),
              const SizedBox(height: 4),
              Text(t.title.toUpperCase(), style: AppTheme.label(color: palette.muted, size: 9.9)),
              const SizedBox(height: 2),
              HintText(t.hint),
            ],
          ),
        ),
      );
      if (t.count == null) return KeyedSubtree(key: Key('coverage-tile-$i'), child: body);
      return Tooltip(
        message: open == i ? 'Hide the devices' : 'Show the devices',
        child: InkWell(key: Key('coverage-tile-$i'), borderRadius: BorderRadius.circular(12), onTap: () => onTap(i), child: body),
      );
    }

    // One row of six when they fit; otherwise as many to a row as the width holds.
    return LayoutBuilder(
      builder: (context, box) {
        if (box.maxWidth >= 1100) {
          return IntrinsicHeight(
            child: Row(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                for (var i = 0; i < tiles.length; i++) ...[
                  if (i > 0) const SizedBox(width: 12),
                  Expanded(child: tile(i)),
                ],
              ],
            ),
          );
        }
        final width = box.maxWidth >= 600 ? (box.maxWidth - 24) / 3 : (box.maxWidth - 12) / 2;
        return Wrap(spacing: 12, runSpacing: 12, children: [for (var i = 0; i < tiles.length; i++) SizedBox(width: width, child: tile(i))]);
      },
    );
  }
}

/// The devices behind the open tile, as rows.
class _OpenList extends StatelessWidget {
  const _OpenList({required this.index, required this.data});

  final int index;
  final FleetCoverage data;

  @override
  Widget build(BuildContext context) {
    final rows = <Widget>[];
    late final int count;
    late final bool truncated;

    Widget row(int i, List<Widget> cells, Widget? action) => Padding(
          key: Key('coverage-row-$index-$i'),
          padding: const EdgeInsets.symmetric(vertical: 3),
          child: Row(children: [for (final c in cells) c, ?action]),
        );
    Widget cell(String? text, {int flex = 3, bool mono = false}) => Expanded(
          flex: flex,
          child: text == null
              ? const Align(alignment: Alignment.centerLeft, child: NoValue())
              : Text(text, overflow: TextOverflow.ellipsis, style: mono ? AppTheme.mono(color: context.palette.text, size: 12) : null),
        );
    Widget hint(String? text, {int flex = 4}) => Expanded(flex: flex, child: HintText(text ?? '—'));
    String? seen(DateTime? at) => at == null ? null : 'seen ${hostRelativeAgo(at) ?? DateFormat('d MMM').format(at.toLocal())}';
    Widget hostLink(String serial) => LinkText(label: 'Open', onTap: () => context.go(Routes.hostsSearch(serial)));
    Widget snipeLink(String? link) =>
        link == null ? const SizedBox.shrink() : LinkText(label: 'Open in Snipe-IT', onTap: () => locator<PageNavigator>().openInNewTab(link));

    switch (index) {
      case 0:
        final l = data.inCrowdStrikeNotKintsugi;
        count = l.count;
        truncated = l.truncated;
        for (var i = 0; i < l.items.length; i++) {
          final d = l.items[i];
          rows.add(row(i, [
            cell(d.hostname),
            cell(d.serial, mono: true),
            hint([d.platform, d.productType].whereType<String>().join(' · ')),
            hint(seen(d.lastSeenUtc), flex: 2),
            hint(d.agentVersion == null ? null : 'agent ${d.agentVersion}', flex: 2),
          ], null));
        }
      case 1:
        final l = data.inKintsugiNotCrowdStrike;
        count = l.count;
        truncated = l.truncated;
        for (var i = 0; i < l.items.length; i++) {
          final h = l.items[i];
          rows.add(row(i, [
            cell(h.hostname),
            cell(h.serial, mono: true),
            hint(h.word == null ? null : crowdStrikeLabel(h.word!), flex: 3),
            hint(seen(h.lastSeenUtc)?.replaceFirst('seen', 'checked in'), flex: 3),
          ], hostLink(h.serial)));
        }
      case 2:
        final l = data.notInSnipe;
        count = l.count;
        truncated = l.truncated;
        for (var i = 0; i < l.items.length; i++) {
          final h = l.items[i];
          rows.add(row(i, [
            cell(h.hostname),
            cell(h.serial, mono: true),
            hint(h.platform, flex: 2),
            hint(h.reason, flex: 5),
          ], hostLink(h.serial)));
        }
      case 3:
        final l = data.retiredButOnline;
        count = l.count;
        truncated = l.truncated;
        for (var i = 0; i < l.items.length; i++) {
          final h = l.items[i];
          rows.add(row(i, [
            cell(h.hostname),
            cell(h.serial, mono: true),
            hint(h.snipeStatus, flex: 3),
            hint(h.assetTag, flex: 2),
            hint(seen(h.lastSeenUtc)?.replaceFirst('seen', 'checked in'), flex: 3),
          ], Row(mainAxisSize: MainAxisSize.min, children: [hostLink(h.serial), const SizedBox(width: 10), snipeLink(h.link)])));
        }
      case 5:
        final l = data.onlineInCrowdStrikeSilentInKintsugi;
        count = l.count;
        truncated = l.truncated;
        for (var i = 0; i < l.items.length; i++) {
          final h = l.items[i];
          rows.add(row(i, [
            cell(h.hostname),
            cell(h.serial, mono: true),
            hint(h.reason, flex: 6),
          ], hostLink(h.serial)));
        }
      default:
        final l = data.deployedNotInKintsugi;
        count = l.count;
        truncated = l.truncated;
        for (var i = 0; i < l.items.length; i++) {
          final a = l.items[i];
          rows.add(row(i, [
            cell(a.assetTag, flex: 2),
            cell(a.serial, mono: true),
            hint(a.reason ?? a.model, flex: 4),
            hint(a.status, flex: 2),
          ], snipeLink(a.link)));
        }
    }

    return Column(
      key: Key('coverage-list-$index'),
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        if (rows.isEmpty) const HintText('Nothing here.') else ...rows,
        const SizedBox(height: 6),
        HintText(truncated ? 'Showing the first ${rows.length} of $count.' : 'Showing ${rows.length} of $count.'),
      ],
    );
  }
}
