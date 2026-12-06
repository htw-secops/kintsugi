import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_test/flutter_test.dart';
import '../support/appearance_fakes.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/router/app_router.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/core/theme/theme_cubit.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/server_info_usecases.dart';
import 'package:kintsugi_web/presentation/shell/app_shell.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'session_bloc_test.dart' show FakeSessionRepository, blocFor, readySession;

class _FakeServerInfoRepository implements ServerInfoRepository {
  @override
  Future<String> version() => Completer<String>().future;
}

/// The Applications sidebar entry is a menu with two screens under it.
///
/// The parent highlights on `startsWith`, not equality, for the same reason the Hosts entry does:
/// `/applications/failed` is an Applications route, and a sidebar with nothing highlighted on it
/// reads as having navigated out of the app.
void main() {
  setUp(() {
    SharedPreferences.setMockInitialValues({});
    locator.registerSingleton(GetServerVersion(_FakeServerInfoRepository()));
  });

  tearDown(() => locator.reset());

  Future<void> pumpShell(WidgetTester tester, String location) async {
    tester.view.physicalSize = const Size(1400, 1200);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);

    final preferences = await SharedPreferences.getInstance();
    await tester.pumpWidget(
      MultiBlocProvider(
        providers: [
          BlocProvider.value(value: blocFor(FakeSessionRepository(session: readySession()))),
          BlocProvider(create: (_) => ThemeCubit(preferences)),
          BlocProvider(create: (_) => fakeAppearanceCubit()),
        ],
        child: MaterialApp(
          theme: AppTheme.light(),
          home: AppShell(location: location, child: const SizedBox()),
        ),
      ),
    );
    await tester.pump();
  }

  testWidgets('lists both Applications screens under the menu', (tester) async {
    await pumpShell(tester, Routes.applications);

    expect(find.text('Applications'), findsOneWidget);
    expect(find.text('Currently Installed'), findsOneWidget);
    expect(find.text('Failed Updates'), findsOneWidget);
  });

  /// Read off the `Semantics` each nav entry carries — which is the same `selected` the sidebar
  /// derives its own highlight from, and the state it exposes to assistive technology the way
  /// `aria-current="page"` did. Asserting on that rather than on a colour keeps this test about
  /// which entry is current, not about the palette.
  bool isSelected(WidgetTester tester, String label) => tester
      .widgetList<Semantics>(
        find.byWidgetPredicate((w) => w is Semantics && w.properties.label == label),
      )
      .any((s) => s.properties.selected ?? false);

  /// Alphabetical by label, like every other subnav, which puts Software last.
  testWidgets('lists the Applications screens alphabetically, with Software last', (tester) async {
    await pumpShell(tester, Routes.applicationsSoftware);

    final labels = ['Currently Installed', 'Failed Updates', 'Managed Elsewhere', 'Repair Drafts', 'Software'];
    final ys = [for (final label in labels) tester.getTopLeft(find.text(label)).dy];
    expect(ys, orderedEquals([...ys]..sort()));
    expect(ys.toSet().length, labels.length);
    expect(isSelected(tester, 'Software'), isTrue);
    expect(isSelected(tester, 'Applications'), isTrue);
  });

  testWidgets('keeps Applications highlighted while on Failed Updates', (tester) async {
    await pumpShell(tester, Routes.applicationsFailed);

    expect(isSelected(tester, 'Applications'), isTrue);
    expect(isSelected(tester, 'Failed Updates'), isTrue);
    expect(isSelected(tester, 'Currently Installed'), isFalse);
  });

  testWidgets('highlights Currently Installed rather than Failed Updates on the other screen',
      (tester) async {
    await pumpShell(tester, Routes.applications);

    expect(isSelected(tester, 'Applications'), isTrue);
    expect(isSelected(tester, 'Currently Installed'), isTrue);
    expect(isSelected(tester, 'Failed Updates'), isFalse);
  });

  /// A menu opens only on one of its own pages; the parent entry is how it is opened.
  testWidgets('hides every sub tab on a page with no menu', (tester) async {
    await pumpShell(tester, Routes.hosts);

    for (final label in [
      'Currently Installed',
      'CVE Mapping',
      'Clients',
      'Upgrade Scripts',
      'AI Agent',
    ]) {
      expect(find.text(label), findsNothing, reason: label);
    }
    // The parents stay, so there is always a way to open a group.
    for (final label in ['Applications', 'Vulnerabilities', 'Sync', 'Settings']) {
      expect(find.text(label), findsOneWidget, reason: label);
    }
  });

  testWidgets('shows only the sub tabs of the menu the page belongs to', (tester) async {
    await pumpShell(tester, Routes.upgradeScripts);

    expect(find.text('Clients'), findsOneWidget);
    expect(find.text('Upgrade Scripts'), findsOneWidget);
    expect(find.text('Currently Installed'), findsNothing);
    expect(find.text('AI Agent'), findsNothing);
  });

  testWidgets('shows the Settings and Vulnerabilities sub tabs on their own pages', (tester) async {
    await pumpShell(tester, Routes.settingsGitHub);
    expect(find.text('AI Agent'), findsOneWidget);
    expect(find.text('CVE Mapping'), findsNothing);

    await pumpShell(tester, Routes.vulnerabilitiesMapping);
    expect(find.text('CVE Mapping'), findsOneWidget);
    expect(find.text('AI Agent'), findsNothing);
  });

  /// The menu must not claim a screen that is not under it — `/applications` is a prefix of nothing
  /// else today, but the check is `startsWith`, so this is what would notice if it were.
  testWidgets('is not highlighted from another section', (tester) async {
    await pumpShell(tester, Routes.hosts);

    expect(isSelected(tester, 'Applications'), isFalse);
    expect(isSelected(tester, 'Hosts'), isTrue);
  });
}
