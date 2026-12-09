import 'package:bloc_test/bloc_test.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:kintsugi_web/data/models/restart_policy_mapper.dart';
import 'package:kintsugi_web/domain/entities/enums.dart';
import 'package:kintsugi_web/domain/entities/settings.dart';
import 'package:kintsugi_web/domain/repositories/repositories.dart';
import 'package:kintsugi_web/domain/usecases/settings_usecases.dart';
import 'package:kintsugi_web/presentation/settings/restart_policy_bloc.dart';
import 'package:kintsugi_web/presentation/settings/settings_state.dart';

RestartPolicySettings _policy({List<RestartDepartmentRule> rules = const []}) => RestartPolicySettings(
      deadlineHours: 3,
      quietHours: '22:00-05:00',
      snoozeOptions: const ['1h', '4h'],
      busyExtensionHours: 24,
      finalWarningMinutes: 30,
      countdownMinutes: 5,
      deferDuringCalls: true,
      departmentRules: rules,
      knownDepartments: const ['IT', 'Sales'],
    );

class _FakeRepository implements RestartPolicySettingsRepository {
  _FakeRepository(this.stored);

  RestartPolicySettings stored;
  RestartPolicySettings? lastUpdate;

  @override
  Future<RestartPolicySettings> read() async => stored;

  @override
  Future<RestartPolicySettings> update(RestartPolicySettings settings) async {
    lastUpdate = settings;
    return stored = settings;
  }
}

RestartPolicyBloc _bloc(_FakeRepository repository) => RestartPolicyBloc(
      getSettings: GetRestartPolicySettings(repository),
      updateSettings: UpdateRestartPolicySettings(repository),
    );

void main() {
  const itRule = RestartDepartmentRule(
    department: 'IT',
    treatment: RestartTreatment.advanceNotice,
    deadlineHours: 7,
    advanceNoticeHours: 48,
  );

  test('the mapper writes the treatment by name and reads it back', () {
    final json = restartPolicyToJson(_policy(rules: [itRule]));
    final rule = (json['departmentRules']! as List).single as Map<String, Object?>;
    expect(rule['treatment'], RestartTreatment.advanceNotice.wireName);
    expect(json.containsKey('knownDepartments'), isFalse);

    final read = restartPolicyFromJson({...json, 'knownDepartments': ['IT']});
    expect(read.departmentRules, [itRule]);
    expect(read.knownDepartments, ['IT']);
  });

  test('the mapper writes the rollout by name, and reads a missing or unknown one as off', () {
    const enforcing = RestartPolicySettings(
      deadlineHours: 3,
      quietHours: '22:00-05:00',
      snoozeOptions: ['1h'],
      busyExtensionHours: 24,
      finalWarningMinutes: 30,
      countdownMinutes: 5,
      deferDuringCalls: true,
      rollout: RestartRollout.enforce,
    );
    final json = restartPolicyToJson(enforcing);
    expect(json['rollout'], 'Enforce');
    expect(restartPolicyFromJson(json).rollout, RestartRollout.enforce);
    expect(restartPolicyFromJson({'rollout': 'Prompts'}).rollout, RestartRollout.prompts);
    expect(restartPolicyFromJson(const {}).rollout, RestartRollout.off);
    expect(restartPolicyFromJson({'rollout': 'EverywhereAtOnce'}).rollout, RestartRollout.off);
  });

  test('the mapper sends the days without a restart, and reads a missing one as off', () {
    const weekly = RestartPolicySettings(
      deadlineHours: 8,
      quietHours: '22:00-05:00',
      snoozeOptions: ['1h'],
      busyExtensionHours: 0,
      finalWarningMinutes: 30,
      countdownMinutes: 5,
      deferDuringCalls: true,
      maxUptimeDays: 7,
    );
    final json = restartPolicyToJson(weekly);
    expect(json['maxUptimeDays'], 7);
    expect(restartPolicyFromJson(json).maxUptimeDays, 7);
    expect(restartPolicyFromJson(const {}).maxUptimeDays, 0);
  });

  test('the mapper reads an unknown treatment as advance notice and a missing deadline as null', () {
    final read = restartPolicyFromJson({
      'departmentRules': [
        {'department': 'IT', 'treatment': 'something-new'},
      ],
    });
    expect(read.departmentRules.single.treatment, RestartTreatment.advanceNotice);
    expect(read.departmentRules.single.deadlineHours, isNull);
  });

  blocTest<RestartPolicyBloc, SettingsState<RestartPolicySettings>>(
    'loads the policy',
    build: () => _bloc(_FakeRepository(_policy(rules: [itRule]))),
    act: (bloc) => bloc.add(const RestartPolicyRequested()),
    verify: (bloc) {
      expect(bloc.state.loading, isFalse);
      expect(bloc.state.value?.departmentRules, [itRule]);
    },
  );

  blocTest<RestartPolicyBloc, SettingsState<RestartPolicySettings>>(
    'saves, shows the confirmation, and clears it when the form is edited again',
    build: () => _bloc(_FakeRepository(_policy())),
    act: (bloc) async {
      bloc.add(RestartPolicySaveRequested(_policy(rules: [itRule])));
      await Future<void>.delayed(Duration.zero);
      expect(bloc.state.saved, isTrue);
      bloc.add(const RestartPolicyEdited());
    },
    verify: (bloc) {
      expect(bloc.state.saved, isFalse);
      expect(bloc.state.value?.departmentRules, [itRule]);
    },
  );
}
