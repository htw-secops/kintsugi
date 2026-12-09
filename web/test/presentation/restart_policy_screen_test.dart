import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/core/di/locator.dart';
import 'package:kintsugi_web/core/theme/app_theme.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/settings.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/settings_usecases.dart';
import 'package:kintsugi_web/presentation/settings/restart_policy_screen.dart';

class _Fake implements RestartPolicySettingsRepository {
  _Fake(this.stored);

  RestartPolicySettings stored;
  RestartPolicySettings? saved;

  @override
  Future<RestartPolicySettings> read() async => stored;

  @override
  Future<RestartPolicySettings> update(RestartPolicySettings settings) async => stored = saved = settings;
}

void main() {
  tearDown(() => locator.reset());

  testWidgets('an Exempt rule sends no deadline and the default heads-up, not the hidden values it was edited from',
      (tester) async {
    final repository = _Fake(const RestartPolicySettings(
      deadlineHours: 3,
      quietHours: '22:00-05:00',
      snoozeOptions: ['1h'],
      busyExtensionHours: 24,
      finalWarningMinutes: 30,
      countdownMinutes: 5,
      deferDuringCalls: true,
      departmentRules: [
        RestartDepartmentRule(
            department: 'IT', treatment: RestartTreatment.advanceNotice, deadlineHours: 7, advanceNoticeHours: 999),
      ],
      knownDepartments: ['IT', 'Sales'],
      maxUptimeDays: 7,
    ));
    locator
      ..registerSingleton(GetRestartPolicySettings(repository))
      ..registerSingleton(UpdateRestartPolicySettings(repository));
    tester.view.physicalSize = const Size(1400, 3000);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(tester.view.reset);
    await tester.pumpWidget(MaterialApp(theme: AppTheme.light(), home: const Scaffold(body: RestartPolicySettingsScreen())));
    await tester.pumpAndSettle();

    await tester.tap(find.byType(DropdownButton<RestartTreatment>));
    await tester.pumpAndSettle();
    await tester.tap(find.text(RestartTreatment.exempt.label).last);
    await tester.pumpAndSettle();
    await tester.tap(find.text('Save Restart Policy'));
    await tester.pumpAndSettle();

    expect(repository.saved!.maxUptimeDays, 7, reason: 'the saved days without a restart go back as they were');
    final rule = repository.saved!.departmentRules.single;
    expect(rule.treatment, RestartTreatment.exempt);
    expect(rule.deadlineHours, isNull);
    expect(rule.advanceNoticeHours, RestartPolicySettings.defaultAdvanceNoticeHours);
  });
}
