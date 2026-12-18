import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/data/models/upgrade_script_mapper.dart';
import 'package:kintsugi_web/domain/entities/upgrade_script.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/upgrade_script_usecases.dart';
import 'package:kintsugi_web/presentation/upgrade_scripts/upgrade_scripts_screen.dart';

Map<String, dynamic> _view() => {
      'overview': {
        'repository': 'acme/approvals',
        'defaultBranch': 'main',
        'headCommitSha': 'abc',
        'publishingEnabled': true,
        'thisServerFingerprint': 'sha256:this',
        'approved': [],
        'localScripts': [
          {
            'applicationName': 'winget (any managed application)',
            'platform': 'pm:winget',
            'sha256': 'c6dd6a20aaaa',
            'applications': 12,
            'signed': true,
            'approvedUpstream': false,
            'newerServerScriptAvailable': false,
            'pendingPullRequestNumber': 188,
            'pendingPullRequestUrl': 'https://example.invalid/pull/188',
          },
        ],
        'adoptionCandidates': [],
        'pendingApprovals': [
          {
            'number': 188,
            'url': 'https://example.invalid/pull/188',
            'title': 'Approve the winget upgrade script',
            'sha256Prefix': 'c6dd6a20aaaa',
            'openedUtc': '2026-12-16T02:24:00Z',
            'applications': 12,
          },
          {
            'number': 190,
            'url': 'https://example.invalid/pull/190',
            'title': 'Approve the Chocolatey upgrade script',
            'sha256Prefix': 'ffffffffffff',
            'openedUtc': '2026-12-17T01:00:00Z',
            'applications': 0,
          },
        ],
      },
    };

class _Repository implements UpgradeScriptRepository {
  @override
  Future<UpgradeScriptsView> view() async => upgradeScriptsViewFromJson(_view());

  @override
  Future<UpgradeScriptsView> refresh() => view();

  @override
  Future<UpgradeScriptsView> adopt({
    required String applicationName,
    required String platform,
    required String sha256,
    required String signerFingerprint,
  }) =>
      view();

  @override
  Future<UpgradeScriptsView> takeServerScript({required String platform, required String sha256}) => view();
}

void main() {
  test('the mapper reads the open approval pull requests and the one a script is waiting on', () {
    final overview = upgradeScriptsViewFromJson(_view()).overview;

    expect(overview.pendingApprovals.map((p) => p.number), [188, 190]);
    expect(overview.pendingApprovals.last.applications, 0);
    expect(overview.localScripts.single.pendingPullRequestNumber, 188);
  });

  test('an older server that sends nothing about pull requests reads as none waiting', () {
    final json = _view();
    final overview = json['overview'] as Map<String, dynamic>
      ..remove('pendingApprovals');
    (overview['localScripts'] as List).single
      ..remove('pendingPullRequestNumber')
      ..remove('pendingPullRequestUrl');

    final read = upgradeScriptsViewFromJson(json).overview;

    expect(read.pendingApprovals, isEmpty);
    expect(read.localScripts.single.pendingPullRequestUrl, isNull);
  });

  group('the screen', () {
    setUp(() {
      final repository = _Repository();
      locator
        ..registerSingleton(GetUpgradeScriptsView(repository))
        ..registerSingleton(RefreshApprovedScripts(repository))
        ..registerSingleton(AdoptApprovedScript(repository))
        ..registerSingleton(TakeServerWrittenScript(repository));
    });

    tearDown(() => locator.reset());

    testWidgets('says a signed script is waiting for review and lists every open pull request', (tester) async {
      tester.view.physicalSize = const Size(1500, 2400);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.reset);

      await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: UpgradeScriptsScreen())));
      await tester.pumpAndSettle();

      expect(find.text('WAITING FOR REVIEW ON GITHUB'), findsOneWidget);
      expect(find.text('WAITING FOR REVIEW'), findsOneWidget, reason: 'the chip on the signed script');
      expect(find.text('#188'), findsNWidgets(2), reason: 'in the script row and in the pull request list');
      expect(find.text('#190'), findsOneWidget);
      expect(find.text('Another server'), findsOneWidget);
      expect(find.text('12 applications'), findsOneWidget);
    });
  });
}
