using FluentValidation;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.UpdateHistory.Commands.ReportUpdateHistory;

public class ReportUpdateHistoryCommandValidator : AbstractValidator<ReportUpdateHistoryCommand>
{
    /// <summary>The agent reads the newest 100; this only stops a runaway agent from filling the table.</summary>
    public const int MaxEntries = 200;

    public static readonly IReadOnlyDictionary<string, UpdateHistoryOperation> OperationNames = new Dictionary<string, UpdateHistoryOperation>
    {
        ["INSTALL"] = UpdateHistoryOperation.Install,
        ["UNINSTALL"] = UpdateHistoryOperation.Uninstall,
    };

    public static readonly IReadOnlyDictionary<string, UpdateHistoryResult> ResultNames = new Dictionary<string, UpdateHistoryResult>
    {
        ["IN_PROGRESS"] = UpdateHistoryResult.InProgress,
        ["SUCCEEDED"] = UpdateHistoryResult.Succeeded,
        ["SUCCEEDED_WITH_ERRORS"] = UpdateHistoryResult.SucceededWithErrors,
        ["FAILED"] = UpdateHistoryResult.Failed,
        ["ABORTED"] = UpdateHistoryResult.Aborted,
    };

    public ReportUpdateHistoryCommandValidator()
    {
        RuleFor(x => x.SerialNumber).NotEmpty().MaximumLength(128);
        RuleFor(x => x.Entries).Cascade(CascadeMode.Stop).NotNull().Must(e => e.Count <= MaxEntries)
            .WithMessage($"At most {MaxEntries} entries in one report.");
        RuleForEach(x => x.Entries).ChildRules(e =>
        {
            e.RuleFor(x => x.Title).NotEmpty().MaximumLength(HostUpdateHistoryEntry.MaxTitleLength);
            e.RuleFor(x => x.UpdateId).Must(id => id is null || (id.Length == HostUpdateHistoryEntry.UpdateIdLength && Guid.TryParse(id, out _)))
                .WithMessage("An update id is a GUID.");
            e.RuleFor(x => x.Operation).Must(o => OperationNames.ContainsKey(o)).WithMessage("Unknown operation.");
            e.RuleFor(x => x.Result).Must(r => ResultNames.ContainsKey(r)).WithMessage("Unknown result.");
            e.RuleFor(x => x.ErrorCode).Must(IsErrorCode).When(x => !string.IsNullOrEmpty(x.ErrorCode))
                .WithMessage("An error code is 0x followed by 1 to 16 hex digits.");
        });
    }

    private static bool IsErrorCode(string? code) =>
        code is { Length: >= 3 and <= HostUpdateHistoryEntry.MaxErrorCodeLength } && code.StartsWith("0x", StringComparison.Ordinal) && code[2..].All(Uri.IsHexDigit);
}
