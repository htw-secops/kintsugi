import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/autonomy.dart';
import 'package:kintsugi_web/presentation/autonomy/autonomy_stock.dart';

/// The collapsed stock row under the Autonomy causes (IP-1343). Made-up names.
void main() {
  testWidgets('says how many are in stock and not counted, and opens to the names', (tester) async {
    await tester.pumpWidget(MaterialApp(
      theme: AppTheme.light(),
      home: Scaffold(
        body: SingleChildScrollView(
          child: StockRetiringRow(
            stock: AutonomyStock(count: 3, items: [
              const AutonomyStockHost(hostId: 'a', hostname: 'PC-0001'),
              AutonomyStockHost(hostId: 'b', hostname: 'PC-0002', lastSeenUtc: DateTime.utc(2026, 12, 1)),
            ]),
          ),
        ),
      ),
    ));

    expect(find.text('In stock, waiting for wipe or disposal: 3 (not counted)'), findsOneWidget);
    expect(find.text('PC-0001'), findsNothing); // collapsed

    await tester.tap(find.byKey(const Key('stock-retiring-tile')));
    await tester.pumpAndSettle();

    expect(find.text('PC-0001'), findsOneWidget);
    expect(find.text('PC-0002'), findsOneWidget);
    expect(find.text('Showing the first 2 of 3.'), findsOneWidget);
  });
}
