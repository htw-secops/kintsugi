import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';

import '../../core/router/app_router.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/theme/app_theme.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/autonomy.dart';
import '../hosts/hosts_format.dart';

/// One collapsed row under the causes (IP-1343): "In stock, waiting for wipe or disposal: N (not counted)". These PCs are IT stock
/// in Snipe-IT (status type pending, archived or undeployable, not checked out), so they are in no figure on the page and in no
/// "call the user" list. They are still patched if they check in. Opening the row lists the first 200 by name.
class StockRetiringRow extends StatelessWidget {
  const StockRetiringRow({super.key, required this.stock});

  final AutonomyStock stock;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    return Container(
      key: const Key('stock-retiring-row'),
      decoration: BoxDecoration(border: Border.all(color: palette.border), borderRadius: BorderRadius.circular(4)),
      child: Theme(
        data: Theme.of(context).copyWith(dividerColor: Colors.transparent),
        child: ExpansionTile(
          key: const Key('stock-retiring-tile'),
          title: Text('In stock, waiting for wipe or disposal: ${stock.count} (not counted)', style: AppTheme.label(color: palette.muted, size: 13)),
          childrenPadding: const EdgeInsets.fromLTRB(16, 0, 16, 12),
          expandedCrossAxisAlignment: CrossAxisAlignment.start,
          children: [
            for (final h in stock.items)
              Padding(
                padding: const EdgeInsets.symmetric(vertical: 2),
                child: Row(children: [
                  Expanded(flex: 3, child: Text(h.hostname, overflow: TextOverflow.ellipsis)),
                  Expanded(flex: 3, child: HintText(h.lastSeenUtc == null ? 'never checked in' : 'checked in ${hostRelativeAgo(h.lastSeenUtc!) ?? ''}')),
                  LinkText(label: 'Open', onTap: () => context.go(Routes.hostsSearch(h.hostname))),
                ]),
              ),
            if (stock.count > stock.items.length) HintText('Showing the first ${stock.items.length} of ${stock.count}.'),
          ],
        ),
      ),
    );
  }
}
