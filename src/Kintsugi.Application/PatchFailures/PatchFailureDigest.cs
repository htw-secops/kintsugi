using System.Globalization;
using System.Text;
using Kintsugi.Application.DeviceInvestigations;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.PatchFailures;

/// <summary>
/// The daily Slack post about application failures that need a person (IP-1192): Shane had five AI repair drafts
/// wait three days for his signature on 11-14 Dec because nothing told him. Pure, so the rules are testable without
/// a clock or a webhook; <see cref="PostPatchFailureDigestCommandHandler"/> does the reading and the posting.
/// </summary>
/// <remarks>
/// Operating-system rows are out of scope (<see cref="PatchFailureDto.IsOperatingSystemUpdate"/>): the device repair
/// ladder has its own alert. Only counts go out, never a hostname, serial or user, and every name and cause is
/// untrusted text (an agent or the AI wrote it), so it goes through the same escaping as the device alert
/// (<see cref="DeviceInvestigationWriter.Plain"/>, <see cref="DeviceInvestigationWriter.Defang"/>).
/// </remarks>
public static class PatchFailureDigest
{
    /// <summary>A row with no draft counts as stuck once it has been failing this long...</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromDays(3);

    /// <summary>...and only while it is still failing: a last failure older than this is a PC that is offline or a row
    /// waiting to close by itself, neither of which needs a person.</summary>
    public static readonly TimeSpan StillFailingWithin = TimeSpan.FromDays(2);

    public const int MaxBulletsPerSection = 15;

    /// <summary>The earliest hour (Sydney) the post goes out.</summary>
    public const int PostHour = 8;

    /// <summary>The path of Failed Updates as the router serves it. The web app uses Flutter's default hash URL
    /// strategy (<c>AppRouter.applicationsFailed</c> is <c>/applications/failed</c>), so the route lives after the
    /// <c>#</c>; the path before it only has to be served index.html by nginx.</summary>
    public const string FailedUpdatesPath = "/hosts#/applications/failed";

    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    /// <summary>One line of the post: an application on a platform, across every PC it fails on.</summary>
    public record Group(string Application, string Platform, int PcCount, DateTimeOffset DueUtc, DateTimeOffset DateUtc, string? Cause);

    public record Digest(IReadOnlyList<Group> Signature, IReadOnlyList<Group> Stuck, bool AnyNew, string? Text)
    {
        public bool AnyRows => Signature.Count + Stuck.Count > 0;
    }

    /// <summary>The message, or null when nothing needs a person.</summary>
    public static string? Compose(IReadOnlyList<PatchFailureDto> rows, DateTimeOffset nowUtc, DateTimeOffset? lastPostedUtc, string? consoleBaseUrl) =>
        Analyse(rows, nowUtc, lastPostedUtc, consoleBaseUrl).Text;

    public static Digest Analyse(IReadOnlyList<PatchFailureDto> rows, DateTimeOffset nowUtc, DateTimeOffset? lastPostedUtc, string? consoleBaseUrl)
    {
        var apps = rows.Where(r => r.Resolution == PatchFailureResolution.Outstanding && !r.IsOperatingSystemUpdate).ToList();

        var signature = apps
            .Where(r => r.RepairDraftedUtc is not null)
            .GroupBy(r => (r.ApplicationName, Platform: PlatformLabel(r.Platform)))
            .Select(g =>
            {
                var drafted = g.Max(r => r.RepairDraftedUtc!.Value);
                return new Group(g.Key.ApplicationName, g.Key.Platform, g.Select(r => r.HostId).Distinct().Count(), drafted, drafted, null);
            })
            .ToList();

        var stuck = apps
            .Where(r => r.RepairDraftedUtc is null
                && nowUtc - r.FirstFailedUtc >= StuckAfter
                && nowUtc - r.LastFailedUtc <= StillFailingWithin
                && r.FailureCount >= 2)
            .GroupBy(r => (r.ApplicationName, Platform: PlatformLabel(r.Platform)))
            .Select(g =>
            {
                var since = g.Min(r => r.FirstFailedUtc);
                var cause = g.Select(r => r.CauseTitle ?? r.FailureCategory)
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .GroupBy(c => c)
                    .OrderByDescending(c => c.Count())
                    .Select(c => c.Key)
                    .FirstOrDefault();
                return new Group(g.Key.ApplicationName, g.Key.Platform, g.Select(r => r.HostId).Distinct().Count(), since + StuckAfter, since, cause);
            })
            .ToList();

        bool IsNew(Group g) => lastPostedUtc is null || g.DueUtc > lastPostedUtc;
        var anyNew = signature.Any(IsNew) || stuck.Any(IsNew);
        var total = signature.Count + stuck.Count;
        if (total == 0)
        {
            return new Digest(signature, stuck, false, null);
        }

        var text = new StringBuilder();
        text.AppendLine(total == 1 ? "*Kintsugi: 1 application update needs you*" : $"*Kintsugi: {total} application updates need you*");
        AppendSection(text, "*Waiting for your signature* (sign on Failed Updates: one signature fixes every PC)", signature, IsNew,
            g => $"fix drafted {Day(g.DateUtc)}");
        AppendSection(text, "*Kintsugi can't fix these by itself*", stuck, IsNew,
            g => $"failing since {Day(g.DateUtc)}" + (g.Cause is null ? "" : $". {Clean(g.Cause)}"));
        if (consoleBaseUrl is not null)
        {
            text.Append($"<{consoleBaseUrl.TrimEnd('/')}{FailedUpdatesPath}|Open Failed Updates>");
        }

        return new Digest(signature, stuck, anyNew, text.ToString().TrimEnd());
    }

    /// <summary>Whether the post goes out now: at most once per Sydney day, from 08:00, and only when something became due
    /// since the last post, or on a Monday (a weekly reminder so an unsigned draft is not mentioned once and forgotten).</summary>
    public static bool IsDue(DateTimeOffset nowUtc, DateTimeOffset? lastPostedUtc, bool anyNew, bool anyRows)
    {
        var now = TimeZoneInfo.ConvertTime(nowUtc, Sydney);
        if (now.Hour < PostHour)
        {
            return false;
        }

        if (lastPostedUtc is { } last && TimeZoneInfo.ConvertTime(last, Sydney).Date == now.Date)
        {
            return false;
        }

        return anyNew || (now.DayOfWeek == DayOfWeek.Monday && anyRows);
    }

    private static void AppendSection(StringBuilder text, string heading, List<Group> groups, Func<Group, bool> isNew, Func<Group, string> detail)
    {
        if (groups.Count == 0)
        {
            return;
        }

        text.AppendLine(heading);
        var ordered = groups.OrderByDescending(g => g.PcCount).ThenBy(g => g.Application, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var g in ordered.Take(MaxBulletsPerSection))
        {
            var pcs = g.PcCount == 1 ? "1 PC" : $"{g.PcCount} PCs";
            text.AppendLine($"• {Clean(g.Application)} ({Clean(g.Platform)}): {pcs}, {detail(g)}{(isNew(g) ? " (new)" : "")}");
        }

        if (ordered.Count > MaxBulletsPerSection)
        {
            text.AppendLine($"…and {ordered.Count - MaxBulletsPerSection} more");
        }
    }

    private static string Clean(string text) => DeviceInvestigationWriter.Defang(DeviceInvestigationWriter.Plain(text));

    /// <summary>Platform as the screen shows it: <c>pm:winget</c> reads "winget".</summary>
    private static string PlatformLabel(string? platform) =>
        string.IsNullOrWhiteSpace(platform) ? "unknown platform" : platform.StartsWith("pm:", StringComparison.Ordinal) ? platform[3..] : platform;

    private static string Day(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, Sydney).ToString("d MMM", CultureInfo.InvariantCulture);
}
