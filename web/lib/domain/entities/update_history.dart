import 'package:equatable/equatable.dart';

/// How one entry of Windows Update's own history ended. Names match the server's `UpdateHistoryResult`.
enum UpdateHistoryResult {
  inProgress('Running'),
  succeeded('Succeeded'),
  /// Windows' own word for an install that finished with errors. Kintsugi treats it as failed and retries it, so the page
  /// shows it as Failed; the half-way label never reaches a person.
  succeededWithErrors('Failed'),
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
    this.causeTitle,
    this.explanation,
    this.suggestedFix,
  });

  final DateTime occurredUtc;
  final String title;
  final bool isUninstall;
  final UpdateHistoryResult result;
  final String? errorCode;

  /// For a failed install: why, in plain words, and what to do. Null for every other row.
  final String? causeTitle;
  final String? explanation;
  final String? suggestedFix;

  /// Whether Windows said it finished with errors rather than failing outright.
  bool get finishedWithErrors => result == UpdateHistoryResult.succeededWithErrors;

  bool get isFailure => result == UpdateHistoryResult.failed || finishedWithErrors;

  @override
  List<Object?> get props => [occurredUtc, title, isUninstall, result, errorCode, causeTitle, explanation, suggestedFix];
}

/// One Windows host's own Windows Update history, as its agent last sent it.
class UpdateHistory extends Equatable {
  const UpdateHistory({required this.hostname, required this.entries, this.lastReportedUtc, this.retrying = false,
    this.autoRetry = true,
    this.retriesUsed = 0,
    this.maxRetries = 0,
    this.nextRetryUtc,
    this.retryStopped = false,
  });

  final String hostname;

  /// Newest first.
  final List<UpdateHistoryEntry> entries;

  /// Null when the host has never sent it.
  final DateTime? lastReportedUtc;

  /// Kintsugi has an open Windows update failure for this PC.
  final bool retrying;

  /// False when a retry could not help (a full disk, or a cause the agent repairs): Kintsugi does not retry it.
  final bool autoRetry;
  final int retriesUsed;
  final int maxRetries;

  /// Earliest the next automatic try can happen; it goes out with the PC's next report. Null once stopped.
  final DateTime? nextRetryUtc;

  /// The tries are used up: the failure stays open for a person.
  final bool retryStopped;

  @override
  List<Object?> get props => [hostname, entries, lastReportedUtc, retrying, autoRetry, retriesUsed, maxRetries, nextRetryUtc, retryStopped];
}
