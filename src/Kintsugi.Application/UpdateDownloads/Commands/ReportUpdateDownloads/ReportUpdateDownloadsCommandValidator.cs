using FluentValidation;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.UpdateDownloads.Commands.ReportUpdateDownloads;

public class ReportUpdateDownloadsCommandValidator : AbstractValidator<ReportUpdateDownloadsCommand>
{
    /// <summary>A host rarely has more than a handful of updates pending; this only stops a runaway agent
    /// from filling the table.</summary>
    public const int MaxUpdates = 200;

    /// <summary>The words the agent sends, and what each means here.</summary>
    public static readonly IReadOnlyDictionary<string, UpdateDownloadState> WireNames = new Dictionary<string, UpdateDownloadState>
    {
        ["NOT_STARTED"] = UpdateDownloadState.NotStarted,
        ["DOWNLOADING"] = UpdateDownloadState.Downloading,
        ["READY"] = UpdateDownloadState.Ready,
        ["FAILED"] = UpdateDownloadState.Failed,
        ["BLOCKED"] = UpdateDownloadState.Blocked,
    };

    /// <summary>Why a download was not tried. A closed list, like the health event kinds: an agent cannot
    /// put free text on the screen by choosing its reason.</summary>
    public static readonly IReadOnlySet<string> BlockedReasons = new HashSet<string> { "metered", "low_disk", "low_battery" };

    public ReportUpdateDownloadsCommandValidator()
    {
        RuleFor(x => x.SerialNumber).NotEmpty().MaximumLength(128);
        RuleFor(x => x.Updates).Cascade(CascadeMode.Stop).NotNull().Must(u => u.Count <= MaxUpdates)
            .WithMessage($"At most {MaxUpdates} updates in one report.");
        RuleForEach(x => x.Updates).ChildRules(u =>
        {
            u.RuleFor(x => x.UpdateId).Must(IsGuid).WithMessage("An update id is a GUID.");
            u.RuleFor(x => x.Title).NotEmpty().MaximumLength(HostUpdateDownload.MaxTitleLength);
            u.RuleFor(x => x.State).Must(s => WireNames.ContainsKey(s)).WithMessage("Unknown download state.");
            u.RuleFor(x => x.Detail).MaximumLength(HostUpdateDownload.MaxDetailLength);
            u.RuleFor(x => x).Must(DetailMatchesState).WithName("Detail")
                .WithMessage("FAILED carries an error code like 0x80240022, BLOCKED one of the known reasons, and no other state carries a detail.");
        });
        // Twice would make the unique (host, update) index fail the whole report, not just this entry.
        RuleFor(x => x.Updates).Must(u => u.Select(x => x.UpdateId.ToLowerInvariant()).Distinct().Count() == u.Count)
            .When(x => x.Updates is not null).WithMessage("An update appears twice in one report.");
        RuleFor(x => x.SystemDriveFreeBytes).GreaterThanOrEqualTo(0).When(x => x.SystemDriveFreeBytes is not null);
    }

    private static bool IsGuid(string? id) => id is { Length: HostUpdateDownload.UpdateIdLength } && Guid.TryParse(id, out _);

    private static bool DetailMatchesState(UpdateDownloadInput u) => u.State switch
    {
        "FAILED" => u.Detail is { Length: >= 3 and <= 18 } d && d.StartsWith("0x", StringComparison.Ordinal) && d[2..].All(Uri.IsHexDigit),
        "BLOCKED" => u.Detail is not null && BlockedReasons.Contains(u.Detail),
        _ => string.IsNullOrEmpty(u.Detail),
    };
}
