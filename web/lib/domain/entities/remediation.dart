import 'package:equatable/equatable.dart';

typedef RemediationBoard = ({List<RemediationTask> tasks, DateTime? devicesValidUntilUtc});

/// One thing to fix, with what an administrator did about it. Mirrors `RemediationTaskDto`.
class RemediationTask extends Equatable {
  const RemediationTask({
    required this.key,
    required this.group,
    required this.kind,
    required this.title,
    required this.why,
    required this.affects,
    required this.fix,
    required this.fixKind,
    required this.status,
    this.owner,
    this.startedUtc,
    this.doneUtc,
    this.reopened = false,
    this.target,
  });

  /// Stable across days, so a started task is still started tomorrow.
  final String key;

  /// `now`, `next`, `later`, `blocked` or `done`.
  final String group;

  /// `kev`, `cve`, `patching`, `script` or `mapping`.
  final String kind;
  final String title;
  final String why;
  final String affects;

  /// What starts the work, in words ("Patch now"); [fixKind] says which screen that is.
  final String fix;
  final String fixKind;

  /// `open`, `inProgress`, `done`, `blocked` or `waiting` (a signed fix exists; devices have not updated yet).
  final String status;
  final String? owner;
  final DateTime? startedUtc;
  final DateTime? doneUtc;

  /// Marked done on an earlier day and the problem is still there.
  final bool reopened;

  /// The application the task is about, so its fix can open on that one. Null when it is about many things.
  final String? target;

  bool get isDone => status == 'done';
  bool get isStarted => status == 'inProgress';

  @override
  List<Object?> get props => [key, group, kind, title, why, affects, fix, fixKind, status, owner, startedUtc, doneUtc, reopened, target];
}
