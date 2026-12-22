import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/enums.dart';
import '../../domain/entities/settings.dart';
import '../../domain/usecases/settings_usecases.dart';
import 'restart_policy_bloc.dart';
import 'settings_state.dart';

/// When a Windows host that has installed updates is asked to restart, and which departments are treated differently:
/// developers and IT, say, whose long-running work a surprise restart can undo, can be told the exact restart time
/// well in advance.
class RestartPolicySettingsScreen extends StatelessWidget {
  const RestartPolicySettingsScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => RestartPolicyBloc(
          getSettings: locator<GetRestartPolicySettings>(),
          updateSettings: locator<UpdateRestartPolicySettings>(),
        )..add(const RestartPolicyRequested()),
        child: const _RestartPolicyForm(),
      );
}

/// One department rule as it is being edited. The numbers are text until Save, parsed leniently: the server validates.
class _RuleDraft {
  _RuleDraft({required this.department, required this.treatment, String deadline = '', String notice = ''})
      : deadline = TextEditingController(text: deadline),
        notice = TextEditingController(text: notice);

  String department;
  RestartTreatment treatment;
  final TextEditingController deadline;
  final TextEditingController notice;

  void dispose() {
    deadline.dispose();
    notice.dispose();
  }
}

class _RestartPolicyForm extends StatefulWidget {
  const _RestartPolicyForm();

  @override
  State<_RestartPolicyForm> createState() => _RestartPolicyFormState();
}

class _RestartPolicyFormState extends State<_RestartPolicyForm> {
  final _deadlineHours = TextEditingController();
  final _quietHours = TextEditingController();
  final _busyHours = TextEditingController();
  final _finalWarning = TextEditingController();
  final _countdown = TextEditingController();
  final _maxUptimeDays = TextEditingController();

  final Set<String> _snoozes = {};
  final List<_RuleDraft> _rules = [];
  RestartRollout _rollout = RestartRollout.off;
  List<String> _knownDepartments = const [];

  @override
  void dispose() {
    for (final controller in [_deadlineHours, _quietHours, _busyHours, _finalWarning, _countdown, _maxUptimeDays]) {
      controller.dispose();
    }
    for (final rule in _rules) {
      rule.dispose();
    }
    super.dispose();
  }

  void _edited() => context.read<RestartPolicyBloc>().add(const RestartPolicyEdited());

  /// Fills the controls from what the server holds. Driven by a listener, not the builder: a builder that assigned to a
  /// controller would fight the operator for the cursor on every keystroke.
  void _hydrate(RestartPolicySettings settings) {
    _deadlineHours.text = settings.deadlineHours.toString();
    _quietHours.text = settings.quietHours;
    _busyHours.text = settings.busyExtensionHours.toString();
    _finalWarning.text = settings.finalWarningMinutes.toString();
    _countdown.text = settings.countdownMinutes.toString();
    _maxUptimeDays.text = settings.maxUptimeDays.toString();
    for (final rule in _rules) {
      rule.dispose();
    }
    setState(() {
      _snoozes
        ..clear()
        ..addAll(settings.snoozeOptions);
      _knownDepartments = settings.knownDepartments;
      _rollout = settings.rollout;
      _rules
        ..clear()
        ..addAll([
          for (final rule in settings.departmentRules)
            _RuleDraft(
              department: rule.department,
              treatment: rule.treatment,
              deadline: rule.deadlineHours?.toString() ?? '',
              notice: rule.advanceNoticeHours.toString(),
            ),
        ]);
    });
  }

  /// The departments not yet in a rule, ignoring case as the server does, for the next one to add.
  List<String> get _unusedDepartments => [
        for (final department in _knownDepartments)
          if (!_rules.any((rule) => rule.department.trim().toLowerCase() == department.toLowerCase())) department,
      ];

  void _addRule() {
    final unused = _unusedDepartments;
    if (unused.isEmpty) return;
    setState(() => _rules.add(_RuleDraft(
          department: unused.first,
          treatment: RestartTreatment.advanceNotice,
          notice: RestartPolicySettings.defaultAdvanceNoticeHours.toString(),
        )));
    _edited();
  }

  void _removeRule(_RuleDraft rule) {
    setState(() => _rules.remove(rule));
    rule.dispose();
    _edited();
  }

  void _save() {
    context.read<RestartPolicyBloc>().add(RestartPolicySaveRequested(RestartPolicySettings(
          // Parsed leniently on purpose, as on the patching policy: the server holds the limits, and a second copy of
          // them here would only drift. A blank field falls back to the default the server would use.
          deadlineHours: int.tryParse(_deadlineHours.text) ?? 72,
          quietHours: _quietHours.text.trim(),
          // In the order the agent offers them, not the order they were ticked.
          snoozeOptions: [for (final option in RestartPolicySettings.allowedSnoozeOptions) if (_snoozes.contains(option)) option],
          busyExtensionHours: int.tryParse(_busyHours.text) ?? 24,
          finalWarningMinutes: int.tryParse(_finalWarning.text) ?? 30,
          countdownMinutes: int.tryParse(_countdown.text) ?? 5,
          deferDuringCalls: true,
          rollout: _rollout,
          // Blank is off, never a guess at a number of days.
          maxUptimeDays: int.tryParse(_maxUptimeDays.text) ?? 0,
          departmentRules: [
            for (final rule in _rules)
              RestartDepartmentRule(
                department: rule.department,
                treatment: rule.treatment,
                // An Exempt rule hides these two fields, so a stale hidden value must not be sent: the server would
                // reject it with an error no visible field can show.
                deadlineHours: rule.treatment == RestartTreatment.exempt ? null : int.tryParse(rule.deadline.text),
                advanceNoticeHours: rule.treatment == RestartTreatment.exempt
                    ? RestartPolicySettings.defaultAdvanceNoticeHours
                    : int.tryParse(rule.notice.text) ?? RestartPolicySettings.defaultAdvanceNoticeHours,
              ),
          ],
        )));
  }

  Widget _number(TextEditingController controller, SettingsState<RestartPolicySettings> state, String property,
          {double width = 128, String? hint}) =>
      SizedBox(
        width: width,
        child: KintsugiTextField(
          controller: controller,
          hintText: hint,
          keyboardType: TextInputType.number,
          enabled: !state.saving,
          errorText: state.errorFor(property),
          onChanged: (_) => _edited(),
        ),
      );

  @override
  Widget build(BuildContext context) => BlocConsumer<RestartPolicyBloc, SettingsState<RestartPolicySettings>>(
        listenWhen: (previous, current) => previous.value != current.value && current.value != null,
        listener: (context, state) => _hydrate(state.value!),
        builder: (context, state) => PageScaffold(
          title: 'Restart Policy',
          subtitle: 'When a Windows PC that has installed updates, or has gone too long without a restart, is asked to '
              'restart: a reminder first, then a final warning and a restart at the deadline. Departments can be treated differently, for example developers '
              'and IT, whose long-running work a surprise restart can undo.',
          children: [
            if (state.error != null) AlertBox.error(state.error!),
            if (state.saved) const AlertBox.success('Restart policy saved.'),
            const AlertBox.info(
              'Windows PCs pick up changes at their next check-in, within an hour. A PC an administrator switched on by '
              'hand (a file on the PC) stays switched on whatever is chosen here.',
            ),
            const AlertBox.info(
              'Out of date a week or more: a PC that is missing a monthly update Microsoft released seven or more days ago '
              '(or whose Windows is no longer serviced) is restarted one hour after its updates finish, whatever is chosen here: '
              'a notice, a 30-minute warning and a 5-minute countdown, with no snooze and no extra time. Departments with a rule '
              'keep it.',
            ),
            SettingsFormPanel(
              children: [
                LabelledField(
                  label: 'Switched on',
                  hints: const [
                    HintText('Whether PCs are reminded, and whether they are restarted at the deadline. Until this is on, '
                        'a PC that has installed updates restarts only when its user restarts it.'),
                  ],
                  child: KintsugiDropdown<RestartRollout>(
                    value: _rollout,
                    items: RestartRollout.values,
                    labelOf: (value) => value.label,
                    onChanged: state.saving
                        ? null
                        : (value) {
                            setState(() => _rollout = value);
                            _edited();
                          },
                  ),
                ),
                if (state.errorFor('Rollout') != null)
                  Text(state.errorFor('Rollout')!, style: TextStyle(color: context.palette.red)),
                const SubHeadingTight('For everyone'),
                LabelledField(
                  label: 'Deadline',
                  hints: const [HintText('Hours from when a restart is needed until the restart, for example 8, or 72 for three days. The final warning comes just before it, and the reminder repeats every hour until then.')],
                  child: _number(_deadlineHours, state, 'DeadlineHours'),
                ),
                LabelledField(
                  label: 'Days without a restart',
                  hints: const [
                    HintText('A PC that has not restarted in this many days needs a restart even with no updates waiting, '
                        'for example 7. The reminders, deadline and restart above follow. 0 is off. Shutting down does '
                        'not count when Windows Fast Startup is on: only a restart does.'),
                  ],
                  child: _number(_maxUptimeDays, state, 'MaxUptimeDays'),
                ),
                LabelledField(
                  label: 'Quiet hours',
                  hints: const [
                    HintText('The PC\'s own local time, for example 22:00-05:00. An idle PC may be restarted silently then. '
                        'Not for departments told the exact time in advance.'),
                  ],
                  child: SizedBox(
                    width: 200,
                    child: KintsugiTextField(
                      controller: _quietHours,
                      enabled: !state.saving,
                      errorText: state.errorFor('QuietHours'),
                      onChanged: (_) => _edited(),
                    ),
                  ),
                ),
                LabelledField(
                  label: 'Final warning (minutes)',
                  hints: const [HintText('How long before the deadline the final warning appears. It says WSL, Docker and virtual machines will close.')],
                  child: _number(_finalWarning, state, 'FinalWarningMinutes'),
                ),
                LabelledField(
                  label: 'Countdown (minutes)',
                  hints: const [HintText('The last countdown, which cannot be dismissed, before the restart.')],
                  child: _number(_countdown, state, 'CountdownMinutes'),
                ),
                LabelledField(
                  label: 'I\'m busy extension (hours)',
                  hints: const [HintText('One extension per update, asked for from the final warning. 0 offers none, so the restart happens at the deadline.')],
                  child: _number(_busyHours, state, 'BusyExtensionHours'),
                ),
                LabelledField(
                  label: 'Reminder choices',
                  hints: const [HintText('What the reminder offers besides Restart now.')],
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      for (final option in RestartPolicySettings.allowedSnoozeOptions)
                        KintsugiCheckbox(
                          label: switch (option) {
                            '1h' => 'In 1 hour',
                            '4h' => 'In 4 hours',
                            _ => 'Tonight',
                          },
                          value: _snoozes.contains(option),
                          onChanged: state.saving
                              ? (_) {}
                              : (on) {
                                  setState(() => on ? _snoozes.add(option) : _snoozes.remove(option));
                                  _edited();
                                },
                        ),
                      if (state.errorFor('SnoozeOptions') != null)
                        Text(state.errorFor('SnoozeOptions')!, style: TextStyle(color: context.palette.red)),
                    ],
                  ),
                ),
                KintsugiCheckbox(
                  label: 'Hold the restart back once for a call or presentation',
                  // Always on: the server refuses a policy that lets a forced restart hit a live call.
                  value: true,
                  onChanged: (_) {},
                ),
                const SubHeadingTight('Departments treated differently'),
                const HintText(
                  'Everyone else, and any PC with no department, gets the policy above. A department is matched exactly as '
                  'the inventory spells it, ignoring capitals and spaces.',
                ),
                if (_knownDepartments.isEmpty)
                  const HintText('No departments are in the inventory yet. Import them from the Hosts page, then come back.'),
                for (var index = 0; index < _rules.length; index++) _ruleEditor(state, index),
                Align(
                  alignment: Alignment.centerLeft,
                  child: SecondaryButton(
                    label: 'Add a department',
                    onPressed: state.saving || _unusedDepartments.isEmpty ? null : _addRule,
                  ),
                ),
                Align(
                  alignment: Alignment.centerLeft,
                  child: PrimaryButton(label: 'Save Restart Policy', busy: state.saving, onPressed: state.loading ? null : _save),
                ),
              ],
            ),
          ],
        ),
      );

  Widget _ruleEditor(SettingsState<RestartPolicySettings> state, int index) {
    final rule = _rules[index];
    // The choice of departments includes this rule's own, even if the inventory no longer has it.
    final choices = {
      rule.department,
      ..._unusedDepartments,
    }.toList();
    final advance = rule.treatment == RestartTreatment.advanceNotice;
    final error = state.errorFor('DepartmentRules[$index].Department') ?? state.errorFor('DepartmentRules');

    return Container(
      margin: const EdgeInsets.only(top: 10),
      padding: const EdgeInsets.all(12),
      decoration: BoxDecoration(
        border: Border.all(color: context.palette.border),
        borderRadius: BorderRadius.circular(8),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          KintsugiDropdown<String>(
            value: rule.department,
            items: choices,
            onChanged: state.saving
                ? null
                : (value) {
                    setState(() => rule.department = value);
                    _edited();
                  },
          ),
          const SizedBox(height: 8),
          KintsugiDropdown<RestartTreatment>(
            value: rule.treatment,
            items: RestartTreatment.values,
            labelOf: (value) => value.label,
            onChanged: state.saving
                ? null
                : (value) {
                    setState(() => rule.treatment = value);
                    _edited();
                  },
          ),
          if (advance) ...[
            const SizedBox(height: 8),
            LabelledField(
              label: 'Own deadline (hours)',
              hints: const [HintText('Leave blank for the fleet\'s. The reminders name the exact restart time from the start.')],
              child: _number(rule.deadline, state, 'DepartmentRules[$index].DeadlineHours', hint: 'Same as everyone'),
            ),
            LabelledField(
              label: 'Heads-up (hours before)',
              hints: const [
                HintText('One early notice that says exactly when the restart will happen, even if reminders were postponed. '
                    'These PCs are never restarted silently before that time.'),
              ],
              child: _number(rule.notice, state, 'DepartmentRules[$index].AdvanceNoticeHours'),
            ),
          ],
          if (error != null) Padding(padding: const EdgeInsets.only(top: 6), child: Text(error, style: TextStyle(color: context.palette.red))),
          const SizedBox(height: 8),
          Align(
            alignment: Alignment.centerLeft,
            child: SecondaryButton(label: 'Remove', onPressed: state.saving ? null : () => _removeRule(rule)),
          ),
        ],
      ),
    );
  }
}
