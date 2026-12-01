import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/whats_new.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/whats_new_usecases.dart';
import 'package:kintsugi_web/presentation/whats_new/whats_new_cubit.dart';
import 'package:kintsugi_web/presentation/whats_new/whats_new_screen.dart';
import 'package:shared_preferences/shared_preferences.dart';

class _FakeWhatsNew implements WhatsNewRepository {
  _FakeWhatsNew(this._updates);

  final List<WhatsNewUpdate> _updates;

  @override
  Future<List<WhatsNewUpdate>> updates() async => _updates;
}

WhatsNewUpdate _update(String id, String text) => WhatsNewUpdate(
      id: id,
      date: DateTime.parse(id.substring(0, 10)),
      changes: [WhatsNewChange(WhatsNewKind.added, text)],
    );

/// Which entries the popup shows, and that closing it or opening the page stops it coming back.
void main() {
  final older = _update('2026-11-28-hosts', 'Hosts change');
  final latestA = _update('2026-12-01-b', 'Latest B');
  final latestB = _update('2026-12-01-a', 'Latest A');

  Future<WhatsNewCubit> loaded(List<WhatsNewUpdate> updates) async {
    final cubit = WhatsNewCubit(GetWhatsNew(_FakeWhatsNew(updates)), await SharedPreferences.getInstance());
    await cubit.stream.first;
    return cubit;
  }

  test('a browser that has never seen it is shown the latest day only', () async {
    SharedPreferences.setMockInitialValues({});
    final cubit = await loaded([latestA, latestB, older]);
    expect(cubit.state.unseen, [latestA, latestB]);
    expect(cubit.state.updates, hasLength(3));
  });

  test('once seen, only entries added since are shown, whatever their date', () async {
    SharedPreferences.setMockInitialValues({});
    final first = await loaded([latestA, older]);
    await first.markSeen();
    expect(first.state.unseen, isEmpty);

    // Written before the newest one this browser has seen, but merged after it.
    final late = _update('2026-11-30-late', 'Merged late');
    final next = await loaded([latestA, late, older]);
    expect(next.state.unseen, [late]);
  });

  /// Created by the provider, lazily, as the shell creates it: the popup's listener has to be
  /// subscribed before the entries arrive.
  Future<void> pump(WidgetTester tester, SharedPreferences preferences, {required Widget child}) =>
      tester.pumpWidget(
        BlocProvider(
          create: (_) => WhatsNewCubit(GetWhatsNew(_FakeWhatsNew([latestA, older])), preferences),
          child: MaterialApp(theme: AppTheme.light(), home: Scaffold(body: child)),
        ),
      );

  testWidgets('the popup lists what is unseen, and Got it stores it as seen', (tester) async {
    SharedPreferences.setMockInitialValues({});
    final preferences = await SharedPreferences.getInstance();
    await pump(tester, preferences, child: const WhatsNewPopup(onWhatsNewPage: false, child: SizedBox()));
    await tester.pumpAndSettle();

    expect(find.text("What's new"), findsOneWidget);
    expect(find.text('Latest B'), findsOneWidget);
    expect(find.text('Hosts change'), findsNothing);

    await tester.tap(find.text('Got it'));
    await tester.pumpAndSettle();

    expect(find.text('Latest B'), findsNothing);
    expect(preferences.getStringList(WhatsNewCubit.storageKey), [latestA.id, older.id]);
  });

  testWidgets('opening the page marks everything seen, and no popup covers it', (tester) async {
    SharedPreferences.setMockInitialValues({});
    final preferences = await SharedPreferences.getInstance();
    await pump(tester, preferences, child: const WhatsNewPopup(onWhatsNewPage: true, child: WhatsNewScreen()));
    await tester.pumpAndSettle();

    expect(find.byType(AlertDialog), findsNothing);
    expect(find.text('Hosts change'), findsOneWidget);
    expect(find.text('1 December 2026'), findsOneWidget);
    expect(preferences.getStringList(WhatsNewCubit.storageKey), [latestA.id, older.id]);
  });
}
