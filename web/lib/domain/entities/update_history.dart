import 'package:equatable/equatable.dart';

/// How one entry of Windows Update's own history ended. Names match the server's `UpdateHistoryResult`.
enum UpdateHistoryResult {
  inProgress('In progress'),
  succeeded('Succeeded'),
  succeededWithErrors('Succeeded with errors'),
  failed('Failed'),
  aborted('Cancelled');

  const UpdateHistoryResult(this.label);

  final String label;
}

class UpdateHistoryEntry extends Equatable {
  const UpdateHistoryEntry({
    required this.occurredUtc,
    required this.title,
    required this.isUninstall,
    required this.result,
    this.errorCode,
  });

  final DateTime occurredUtc;
  final String title;
  final bool isUninstall;
  final UpdateHistoryResult result;
  final String? errorCode;

  @override
  List<Object?> get props => [occurredUtc, title, isUninstall, result, errorCode];
}

/// One Windows host's own Windows Update history, as its agent last sent it.
class UpdateHistory extends Equatable {
  const UpdateHistory({required this.hostname, required this.entries, this.lastReportedUtc});

  final String hostname;

  /// Newest first.
  final List<UpdateHistoryEntry> entries;

  /// Null when the host has never sent it.
  final DateTime? lastReportedUtc;

  @override
  List<Object?> get props => [hostname, entries, lastReportedUtc];
}
